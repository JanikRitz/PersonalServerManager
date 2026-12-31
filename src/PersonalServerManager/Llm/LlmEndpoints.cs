using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using PersonalServerManager.Security;

namespace PersonalServerManager.Llm;

public static class LlmEndpoints
{
    public static IServiceCollection AddLlmGateway(this IServiceCollection services)
    {
        services.AddSingleton<LlmGateway>();
        services.AddSingleton<LlmApiKeyService>();
        services.AddSingleton<ToolLlmAccess>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, LlmApiKeyAuthenticationHandler>(
            LlmApiKeyAuthenticationHandler.SchemeName, _ => { });
        services.AddAuthorization();
        return services;
    }

    public static IEndpointRouteBuilder MapLlmEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/llm/v1").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(LlmApiKeyAuthenticationHandler.SchemeName).RequireAuthenticatedUser());
        group.MapGet("/models", async (HttpContext context, ILlmConfigurationStore store) =>
        {
            DisableStatusPages(context);
            try
            {
                var config = await store.GetAsync(context.RequestAborted);
                await context.Response.WriteAsJsonAsync(new
                {
                    @object = "list",
                    data = config.Aliases.Select(alias => new { id = alias.Name, @object = "model", created = 0, owned_by = "personal-server-manager" })
                }, context.RequestAborted);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                await WriteErrorAsync(context, 503, "configuration_unavailable", "Inference configuration is unavailable.");
            }
        });
        group.MapPost("/chat/completions", CompleteAsync).DisableAntiforgery()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(LlmGateway.MaximumJsonBytes));
        return endpoints;
    }

    private static async Task CompleteAsync(HttpContext context, LlmGateway gateway)
    {
        DisableStatusPages(context);
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = LlmGateway.MaximumJsonBytes;
        if (context.Request.ContentLength > LlmGateway.MaximumJsonBytes)
        {
            await WriteErrorAsync(context, 413, "request_too_large", "The request exceeds the 16 MiB limit.");
            return;
        }
        try
        {
            JsonObject request;
            try
            {
                using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                bodyTimeout.CancelAfter(LlmGateway.HeaderTimeout);
                request = JsonNode.Parse(await LlmGateway.ReadBoundedAsync(context.Request.Body,
                    LlmGateway.MaximumJsonBytes, bodyTimeout.Token)) as JsonObject ?? throw new JsonException();
                _ = request.Count;
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or BadHttpRequestException or LlmPayloadLimitException)
            {
                await WriteErrorAsync(context, exception is LlmPayloadLimitException or BadHttpRequestException { StatusCode: 413 } ? 413 : 400,
                    "invalid_request_error", "Provide a JSON object within the 16 MiB request limit.");
                return;
            }
            if (request["model"] is not JsonValue model || !model.TryGetValue<string>(out var alias) || string.IsNullOrWhiteSpace(alias))
            {
                await WriteErrorAsync(context, 400, "invalid_model", "A model alias is required.");
                return;
            }
            if (request["stream"] is not null &&
                (request["stream"] is not JsonValue streamValue || !streamValue.TryGetValue<bool>(out _)))
            {
                await WriteErrorAsync(context, 400, "invalid_request_error", "The stream field must be a boolean.");
                return;
            }
            using var response = await gateway.SendAsync(alias, request, context.RequestAborted);
            if (!response.IsSuccessStatusCode)
            {
                var (status, message) = await DescribeUpstreamErrorAsync(response, context.RequestAborted);
                await WriteErrorAsync(context, status, "upstream_error", message);
                return;
            }
            if (LlmGateway.IsEventStream(response))
            {
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.Headers["X-Accel-Buffering"] = "no";
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await LlmGateway.CopyResponseAsync(response, alias, context.Response.Body, context.RequestAborted);
            }
            else
            {
                // Validate the bounded JSON before starting the HTTP response, so malformed upstreams get JSON errors.
                using var body = new MemoryStream();
                await LlmGateway.CopyResponseAsync(response, alias, body, context.RequestAborted);
                context.Response.ContentType = "application/json";
                body.Position = 0;
                await body.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        }
        catch (LlmGatewayException exception)
        {
            if (!context.Response.HasStarted)
                await WriteErrorAsync(context, exception.StatusCode, exception.Code, exception.Message);
            else if (context.Response.ContentType == "text/event-stream")
            {
                await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
                { error = new { message = exception.Message, type = "server_error", code = exception.Code } }) + "\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            else context.Abort();
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            await WriteErrorAsync(context, 408, "request_timeout", "The request body timed out.");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            if (!context.Response.HasStarted)
                await WriteErrorAsync(context, 503, "upstream_unavailable", "Inference is unavailable.");
            else context.Abort();
        }
    }

    // Client-correctable upstream rejections (for example context overflow) keep their status and bounded message.
    private static async Task<(int Status, string Message)> DescribeUpstreamErrorAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        const string fallback = "The inference instance rejected the request.";
        var upstream = (int)response.StatusCode;
        var status = upstream switch
        {
            400 or 404 or 413 or 422 or 429 or 503 => upstream,
            408 or 504 => 504,
            _ => 502
        };
        if (upstream < 400 || upstream is 401 or 403) return (status, fallback);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var json = JsonNode.Parse(await LlmGateway.ReadBoundedAsync(stream, 64 * 1024, timeout.Token));
            var error = json?["error"];
            var detail = error is JsonValue value && value.TryGetValue<string>(out var text) ? text
                : error?["message"] is JsonValue inner && inner.TryGetValue<string>(out var nested) ? nested : null;
            if (string.IsNullOrWhiteSpace(detail)) return (status, fallback);
            detail = new string(detail.Where(character => !char.IsControl(character) || character == '\n').ToArray()).Trim();
            if (detail.Length > 2000) detail = detail[..2000];
            return (status, $"{fallback} Upstream: {detail}");
        }
        catch (Exception exception) when (exception is JsonException or IOException or HttpRequestException or
            InvalidOperationException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return (status, fallback);
        }
    }

    public static Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        DisableStatusPages(context);
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new
        {
            error = new { message, type = status == 401 ? "authentication_error" : status < 500 ? "invalid_request_error" : "server_error", param = (string?)null, code }
        }, context.RequestAborted);
    }

    private static void DisableStatusPages(HttpContext context)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } feature) feature.Enabled = false;
    }
}
