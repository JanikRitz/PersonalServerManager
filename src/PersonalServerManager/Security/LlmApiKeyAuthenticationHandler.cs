using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;
using PersonalServerManager.Llm;

namespace PersonalServerManager.Security;

public sealed class LlmApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    ILlmConfigurationStore store, ToolLlmAccess tools) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "LlmApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var values = Request.Headers.Authorization;
        if (values.Count != 1) return AuthenticateResult.NoResult();
        var header = values.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();
        try
        {
            var config = await store.GetAsync(Context.RequestAborted);
            if (!LlmApiKeyService.Verify(header[7..], config.ApiKeyHash) && !tools.Verify(header[7..]))
                return AuthenticateResult.Fail("Invalid inference key.");
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "llm-api")], SchemeName);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return AuthenticateResult.Fail("Inference authentication unavailable.");
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return LlmEndpoints.WriteErrorAsync(Context, 401, "invalid_api_key", "A valid inference bearer key is required.");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        LlmEndpoints.WriteErrorAsync(Context, 403, "permission_denied", "Inference access denied.");
}
