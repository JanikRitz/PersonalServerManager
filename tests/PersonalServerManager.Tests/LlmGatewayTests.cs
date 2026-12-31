using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PersonalServerManager.Llm;
using PersonalServerManager.Security;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class LlmGatewayTests
{
    [Fact]
    public async Task DedicatedBearerRejectsAnonymousAndCookieAndRevocationIsImmediate()
    {
        var store = new Store(new([], [new("public", Guid.NewGuid(), "internal")]));
        await using var app = await StartAsync(builder =>
        {
            builder.Services.AddSingleton<ILlmConfigurationStore>(store);
            builder.Services.AddLlmGateway();
            builder.Services.AddAuthentication("cookie").AddCookie("cookie");
        }, app =>
        {
            app.UseStatusCodePagesWithReExecute("/html-error");
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/html-error", () => Results.Content("<html>error</html>", "text/html"));
            app.MapLlmEndpoints();
        });
        using var http = Client(app);
        http.DefaultRequestHeaders.Add("Cookie", ".AspNetCore.cookie=not-a-bearer");
        using var anonymous = await http.GetAsync("/api/llm/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(anonymous.Headers.Location);
        Assert.Equal("application/json", anonymous.Content.Headers.ContentType?.MediaType);
        Assert.Equal("invalid_api_key", (await anonymous.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]!.GetValue<string>());
        var keys = app.Services.GetRequiredService<LlmApiKeyService>();
        var key = await keys.GenerateAndStoreAsync();
        Assert.NotEqual(key, store.Config.ApiKeyHash);
        Assert.Equal(64, store.Config.ApiKeyHash!.Length);
        Assert.True(LlmApiKeyService.Verify(key, store.Config.ApiKeyHash));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var models = await http.GetAsync("/api/llm/v1/models");
        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        Assert.Equal("public", (await models.Content.ReadFromJsonAsync<JsonObject>())!["data"]![0]!["id"]!.GetValue<string>());
        var replacement = await keys.GenerateAndStoreAsync();
        using var old = await http.GetAsync("/api/llm/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", replacement);
        await keys.RevokeAsync();
        using var revoked = await http.GetAsync("/api/llm/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Null(store.Config.ApiKeyHash);

        var tools = app.Services.GetRequiredService<ToolLlmAccess>();
        Assert.Equal(new Uri(http.BaseAddress!, "/api/llm/v1").AbsoluteUri, await tools.GetBaseUrlAsync(CancellationToken.None));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tools.Key);
        using var tool = await http.GetAsync("/api/llm/v1/models");
        Assert.Equal(HttpStatusCode.OK, tool.StatusCode);
    }

    [Fact]
    public async Task RoutesPrefixAndDiscoveryPreservePayloadAndNeverForwardIncomingCredentials()
    {
        var requests = new List<string>();
        JsonObject? captured = null;
        await using var upstream = await StartAsync(_ => { }, app => app.Run(async context =>
        {
            requests.Add(context.Request.Path);
            Assert.Equal("Bearer upstream-secret", context.Request.Headers.Authorization.ToString());
            Assert.Empty(context.Request.Headers.Cookie.ToString());
            Assert.Empty(context.Request.Headers["X-Incoming-Secret"].ToString());
            context.Response.Headers.SetCookie = "upstream-cookie=secret";
            if (context.Request.Method == "GET")
            {
                await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = "discovered-private-model" } } });
                return;
            }
            captured = await context.Request.ReadFromJsonAsync<JsonObject>();
            await context.Response.WriteAsJsonAsync(new
            {
                model = "discovered-private-model",
                choices = new[] { new { message = new { content = "answer", reasoning_content = "reason", tool_calls = new[] { new { id = "tool" } } } } },
                future = new { value = 42 }
            });
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, Address(upstream) + "/prefix/v1", "upstream-secret");
        var store = new Store(new([instance], [new("public", instance.Id, "", true)]));
        await using var app = await ApiAsync(store);
        var keys = app.Services.GetRequiredService<LlmApiKeyService>();
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await keys.GenerateAndStoreAsync());
        http.DefaultRequestHeaders.Add("Cookie", "incoming-secret=hidden");
        http.DefaultRequestHeaders.Add("X-Incoming-Secret", "hidden");
        using var response = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new
        {
            model = "public", messages = new[] { new { role = "user", content = new[] { new { type = "image_url", image_url = new { url = "data:image/png;base64,abc" } } } } },
            tools = new[] { new { type = "function", function = new { name = "test" } } }, future = new { custom = true }
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { "/prefix/v1/models", "/prefix/v1/chat/completions" }, requests);
        Assert.Equal("discovered-private-model", captured!["model"]!.GetValue<string>());
        Assert.True(captured["future"]!["custom"]!.GetValue<bool>());
        Assert.Equal("image_url", captured["messages"]![0]!["content"]![0]!["type"]!.GetValue<string>());
        Assert.NotNull(captured["tools"]);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var json = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("public", json!["model"]!.GetValue<string>());
        Assert.Equal(42, json["future"]!["value"]!.GetValue<int>());
        Assert.Equal("reason", json["choices"]![0]!["message"]!["reasoning_content"]!.GetValue<string>());
        Assert.NotNull(json["choices"]![0]!["message"]!["tool_calls"]);
    }

    [Fact]
    public async Task FragmentedUtf8EventsAreRewrittenAndFlushedBeforeUpstreamCompletes()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = await StartAsync(_ => { }, app => app.Run(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            var first = Encoding.UTF8.GetBytes("event: message\r\ndata: {\"model\":\"private\",\"choices\":[{\"delta\":{\"reasoning_content\":\"🦊é\",\"tool_calls\":[{\"id\":\"t\"}]}}],\"future\":true}\r\n\r\n");
            foreach (var value in first)
            {
                await context.Response.Body.WriteAsync(new[] { value });
                await context.Response.Body.FlushAsync();
            }
            await release.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("data: {\"model\":\"private\",\"choices\":[]}\n\ndata: [DONE]\n\n");
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, Address(upstream) + "/v1");
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        await using var app = await ApiAsync(store);
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await app.Services.GetRequiredService<LlmApiKeyService>().GenerateAndStoreAsync());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/chat/completions")
            { Content = JsonContent.Create(new { model = "public", stream = true, messages = Array.Empty<object>() }) };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            Assert.Equal("event: message", await reader.ReadLineAsync(timeout.Token));
            var data = await reader.ReadLineAsync(timeout.Token);
            var json = JsonNode.Parse(data![6..])!;
            Assert.Equal("public", json["model"]!.GetValue<string>());
            Assert.Equal("🦊é", json["choices"]![0]!["delta"]!["reasoning_content"]!.GetValue<string>());
            Assert.True(json["future"]!.GetValue<bool>());
            Assert.False(release.Task.IsCompleted);
            release.TrySetResult();
            var rest = await reader.ReadToEndAsync(timeout.Token);
            Assert.Contains("\"model\":\"public\"", rest);
            Assert.Contains("data: [DONE]\n\n", rest);
            Assert.DoesNotContain("private", rest);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ErrorsAreSanitizedAndRedirectsAreNotFollowed()
    {
        var requests = 0;
        await using var upstream = await StartAsync(_ => { }, app => app.Run(context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.StatusCode = 302;
            context.Response.Headers.Location = "/secret-target";
            return context.Response.WriteAsync("upstream-secret-private-details");
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, Address(upstream) + "/v1");
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        await using var app = await ApiAsync(store);
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await app.Services.GetRequiredService<LlmApiKeyService>().GenerateAndStoreAsync());
        using var badBody = await http.PostAsync("/api/llm/v1/chat/completions", new StringContent("[]"));
        Assert.Equal(HttpStatusCode.BadRequest, badBody.StatusCode);
        using var duplicate = await http.PostAsync("/api/llm/v1/chat/completions",
            new StringContent("{\"model\":\"public\",\"model\":\"public\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        using var badModel = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new { model = "missing" });
        Assert.Equal(HttpStatusCode.NotFound, badModel.StatusCode);
        using var badStream = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new { model = "public", stream = "true" });
        Assert.Equal(HttpStatusCode.BadRequest, badStream.StatusCode);
        using var response = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("secret", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, requests);
        Assert.Null(response.Headers.Location);
        await upstream.StopAsync();
        using var unavailable = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }

    [Fact]
    public async Task GatewayDoesNotMutateCallerAndBoundsMalformedStreams()
    {
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, "http://127.0.0.1:1/v1");
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        using var gateway = new LlmGateway(store, new StubHandler(async message =>
        {
            var payload = JsonNode.Parse(await message.Content!.ReadAsStringAsync())!;
            Assert.Equal("private", payload["model"]!.GetValue<string>());
            Assert.True(payload["unknown"]!.GetValue<bool>());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { model = "private" }) };
        }));
        var request = new JsonObject { ["model"] = "public", ["unknown"] = true };
        using var raw = await gateway.SendAsync("public", request, CancellationToken.None);
        Assert.Equal("private", (await raw.Content.ReadFromJsonAsync<JsonObject>())!["model"]!.GetValue<string>());
        Assert.Equal("public", request["model"]!.GetValue<string>());
        using var malformed = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + new string('x', LlmGateway.MaximumEventCharacters + 1), Encoding.UTF8, "text/event-stream")
        };
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<LlmGatewayException>(() =>
            LlmGateway.CopyResponseAsync(malformed, "public", output, CancellationToken.None));
        Assert.Equal(502, error.StatusCode);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task RequestLimitAndClientCancellationAreEnforced()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = await StartAsync(_ => { }, app => app.Run(async context =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            catch (OperationCanceledException) { }
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, Address(upstream) + "/v1");
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        await using var app = await ApiAsync(store);
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await app.Services.GetRequiredService<LlmApiKeyService>().GenerateAndStoreAsync());
        using var oversized = new StringContent(new string(' ', LlmGateway.MaximumJsonBytes + 1), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/api/llm/v1/chat/completions", oversized);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var gateway = new LlmGateway(store);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = gateway.SendAsync("public", new JsonObject { ["model"] = "public" }, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task StoppedManagedInstanceIsReportedWithoutContactingItsPort()
    {
        var requests = 0;
        await using var upstream = await StartAsync(_ => { }, app => app.Run(context =>
        {
            Interlocked.Increment(ref requests);
            return context.Response.WriteAsJsonAsync(new { model = "private", choices = Array.Empty<object>() });
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Local llama", LlmProvider.LlamaCpp, Address(upstream) + "/v1",
            Launch: new LlmLaunchSettings());
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        var lifecycle = new Lifecycle();
        using var gateway = new LlmGateway(store, new SocketsHttpHandler(), lifecycle);
        var stopped = await Assert.ThrowsAsync<LlmGatewayException>(() =>
            gateway.SendAsync("public", new JsonObject { ["model"] = "public" }, CancellationToken.None));
        Assert.Equal(503, stopped.StatusCode);
        Assert.Equal("instance_stopped", stopped.Code);
        Assert.Contains("Local llama", stopped.Message);
        Assert.Equal(0, requests);
        lifecycle.Running = true;
        using var response = await gateway.SendAsync("public", new JsonObject { ["model"] = "public" }, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ClientCorrectableUpstreamErrorsKeepStatusAndBoundedMessage()
    {
        await using var upstream = await StartAsync(_ => { }, app => app.Run(context =>
        {
            context.Response.StatusCode = 400;
            return context.Response.WriteAsJsonAsync(new { error = new { code = 400, message = "the request exceeds the available context size" } });
        }));
        var instance = new LlmInstance(Guid.NewGuid(), "Upstream", LlmProvider.OpenAiCompatible, Address(upstream) + "/v1");
        var store = new Store(new([instance], [new("public", instance.Id, "private")]));
        await using var app = await ApiAsync(store);
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await app.Services.GetRequiredService<LlmApiKeyService>().GenerateAndStoreAsync());
        using var response = await http.PostAsJsonAsync("/api/llm/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!;
        Assert.Equal("upstream_error", error["code"]!.GetValue<string>());
        Assert.Contains("exceeds the available context size", error["message"]!.GetValue<string>());
    }

    private sealed class Lifecycle : ILlmInstanceLifecycle
    {
        public bool Running { get; set; }
        public bool IsRunning(Guid id) => Running;
    }

    private static Task<WebApplication> ApiAsync(Store store) => StartAsync(builder =>
    {
        builder.Services.AddSingleton<ILlmConfigurationStore>(store);
        builder.Services.AddLlmGateway();
    }, app =>
    {
        app.UseStatusCodePagesWithReExecute("/html-error");
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/html-error", () => Results.Content("<html>error</html>", "text/html"));
        app.MapLlmEndpoints();
    });

    private static async Task<WebApplication> StartAsync(Action<WebApplicationBuilder> services, Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        services(builder);
        var app = builder.Build();
        configure(app);
        await app.StartAsync();
        return app;
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');

    private static HttpClient Client(WebApplication app) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(Address(app)) };

    private sealed class Store(LlmConfiguration config) : ILlmConfigurationStore
    {
        public LlmConfiguration Config { get; private set; } = config;
        public Task<LlmConfiguration> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Config);
        public Task UpdateAsync(Func<LlmConfiguration, LlmConfiguration> update, CancellationToken cancellationToken = default)
        {
            Config = update(Config);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }
}
