using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PersonalServerManager.Llm;

public sealed class LlmGatewayException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

internal sealed class LlmPayloadLimitException() : IOException("Payload limit exceeded.");

public interface ILlmInstanceLifecycle
{
    bool IsRunning(Guid id);
}

public sealed class LlmGateway : IDisposable
{
    public const int MaximumJsonBytes = 16 * 1024 * 1024;
    public const int MaximumEventCharacters = 1024 * 1024;
    public static readonly TimeSpan HeaderTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ResponseTimeout = TimeSpan.FromMinutes(30);
    private readonly ILlmConfigurationStore _store;
    private readonly HttpClient _http;
    private readonly ILlmInstanceLifecycle? _lifecycle;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public LlmGateway(ILlmConfigurationStore store, ILlmInstanceLifecycle? lifecycle = null) : this(store, new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }, lifecycle) { }

    // The injected transport is owned by this gateway; production uses the constrained default transport.
    public LlmGateway(ILlmConfigurationStore store, HttpMessageHandler handler, ILlmInstanceLifecycle? lifecycle = null)
    {
        _store = store;
        _lifecycle = lifecycle;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // The caller owns the returned response and must dispose it, including for errors.
    public async Task<HttpResponseMessage> SendAsync(string alias, JsonObject request, CancellationToken cancellationToken)
    {
        var config = await _store.GetAsync(cancellationToken);
        var route = config.Aliases.FirstOrDefault(item => string.Equals(item.Name, alias, StringComparison.Ordinal))
            ?? throw new LlmGatewayException(404, "model_not_found", "The requested model alias does not exist.");
        var instance = config.Instances.FirstOrDefault(item => item.Id == route.InstanceId)
            ?? throw new LlmGatewayException(503, "upstream_unavailable", "The configured inference instance is unavailable.");
        // Never contact the port of a stopped managed instance; an unrelated listener could own it.
        if (instance.IsManaged && _lifecycle is not null && !_lifecycle.IsRunning(instance.Id))
            throw new LlmGatewayException(503, "instance_stopped",
                $"The managed inference instance '{instance.Name}' is stopped. Start it in LLM / AI management; requests do not start it.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HeaderTimeout);
        try
        {
            var model = route.Model;
            if (route.DiscoverModel)
            {
                using var discovery = CreateRequest(instance, HttpMethod.Get, "models");
                using var discovered = await _http.SendAsync(discovery, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!discovered.IsSuccessStatusCode) throw Unavailable();
                await using var stream = await discovered.Content.ReadAsStreamAsync(timeout.Token);
                var json = JsonNode.Parse(await ReadBoundedAsync(stream, MaximumJsonBytes, timeout.Token));
                model = json?["data"]?[0]?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(model)) throw Unavailable();
            }
            var payload = (JsonObject)request.DeepClone();
            payload["model"] = model;
            using var upstream = CreateRequest(instance, HttpMethod.Post, "chat/completions");
            upstream.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            return await _http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmGatewayException(504, "upstream_timeout", "The inference instance timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or InvalidOperationException or ArgumentException)
        {
            throw Unavailable();
        }
    }

    private static LlmGatewayException Unavailable() =>
        new(503, "upstream_unavailable", "The inference instance is stopped, unreachable, or not ready.");

    private static HttpRequestMessage CreateRequest(LlmInstance instance, HttpMethod method, string path)
    {
        var root = new Uri(instance.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (root.Scheme is not ("http" or "https") || root.UserInfo.Length != 0 ||
            root.Query.Length != 0 || root.Fragment.Length != 0)
            throw Unavailable();
        var message = new HttpRequestMessage(method, new Uri(root, path));
        if (!string.IsNullOrWhiteSpace(instance.ApiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.ApiKey);
        return message;
    }

    public static bool IsEventStream(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

    public static async Task CopyResponseAsync(HttpResponseMessage response, string alias, Stream destination,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ResponseTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            if (IsEventStream(response))
                await CopyEventsAsync(stream, destination, alias, deadline.Token);
            else
            {
                var payload = JsonNode.Parse(await ReadBoundedAsync(stream, MaximumJsonBytes, deadline.Token))
                    as JsonObject ?? throw new JsonException();
                RewriteModel(payload, alias);
                await JsonSerializer.SerializeAsync(destination, payload, cancellationToken: deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmGatewayException(504, "upstream_timeout", "The inference response timed out.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or IOException or HttpRequestException)
        {
            throw new LlmGatewayException(502, "invalid_upstream_response", "The inference instance returned an invalid response.");
        }
    }

    private static void RewriteModel(JsonObject payload, string alias)
    {
        if (payload.ContainsKey("model")) payload["model"] = alias;
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(InactivityTimeout);
            var read = await stream.ReadAsync(buffer, idle.Token);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximum) throw new LlmPayloadLimitException();
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static async Task CopyEventsAsync(Stream source, Stream destination, string alias, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(source, new UTF8Encoding(false, true), true, 4096, leaveOpen: true);
        var buffer = new char[2048];
        var line = new StringBuilder();
        var lines = new List<string>();
        var eventSize = 0;
        var previousCr = false;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(InactivityTimeout);
            var count = await reader.ReadAsync(buffer.AsMemory(), idle.Token);
            if (count == 0)
            {
                if (line.Length > 0) lines.Add(line.ToString());
                if (lines.Count > 0) await WriteEventAsync(lines, destination, alias, cancellationToken);
                return;
            }
            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                if (previousCr && character == '\n') { previousCr = false; continue; }
                previousCr = character == '\r';
                if (++eventSize > MaximumEventCharacters) throw new JsonException("Event limit exceeded.");
                if (character is '\r' or '\n')
                {
                    if (line.Length == 0)
                    {
                        var done = await WriteEventAsync(lines, destination, alias, cancellationToken);
                        lines.Clear();
                        eventSize = 0;
                        if (done) return;
                    }
                    else { lines.Add(line.ToString()); line.Clear(); }
                }
                else line.Append(character);
            }
        }
    }

    private static async Task<bool> WriteEventAsync(List<string> lines, Stream destination, string alias, CancellationToken cancellationToken)
    {
        var data = lines.Where(line => line == "data" || line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line.Length == 4 ? "" : line[5..].TrimStart(' ')).ToArray();
        var done = false;
        if (data.Length > 0)
        {
            var payload = string.Join("\n", data);
            done = payload.Trim() == "[DONE]";
            if (!done)
            {
                var json = JsonNode.Parse(payload) as JsonObject ?? throw new JsonException();
                RewriteModel(json, alias);
                payload = json.ToJsonString();
            }
            var first = lines.FindIndex(line => line == "data" || line.StartsWith("data:", StringComparison.Ordinal));
            lines.RemoveAll(line => line == "data" || line.StartsWith("data:", StringComparison.Ordinal));
            lines.Insert(first, "data: " + (done ? "[DONE]" : payload));
        }
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n\n");
        await destination.WriteAsync(bytes, cancellationToken);
        await destination.FlushAsync(cancellationToken);
        return done;
    }

    public void Dispose() => _http.Dispose();
}
