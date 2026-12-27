using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;

namespace PersonalServerManager.Security;

public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapGet("/account", async (HttpContext context, IAntiforgery antiforgery, IAdminCredentialStore credentials, string? returnUrl, ILoggerFactory loggerFactory, AutoLoginTokens autoLogin) =>
        {
            var log = loggerFactory.CreateLogger("autologin");
            var diagnostic = $"GET /account authenticated={context.User.Identity?.IsAuthenticated == true} cookie={context.Request.Headers.Cookie}";
            log.LogInformation("{Diagnostic}", diagnostic);
            autoLogin.AppendDiagnostic(diagnostic);
            if (context.User.Identity?.IsAuthenticated == true)
            {
                return Results.Redirect(SafeRedirectTarget(returnUrl));
            }

            var enrollment = await credentials.GetPasswordHashAsync(context.RequestAborted) is null;
            if (enrollment && !IsLoopback(context))
            {
                return Results.Content(AccountPage("Enrollment must be completed from the manager PC.", true, null, returnUrl), "text/html", statusCode: (int)HttpStatusCode.Forbidden);
            }

            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Content(AccountPage(null, enrollment, tokens.RequestToken, returnUrl), "text/html");
        }).AllowAnonymous();

        app.MapPost("/account/enroll", async (HttpContext context, IAntiforgery antiforgery, IAdminCredentialStore credentials, IPasswordHasher<string> hasher) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var returnUrl = form["returnUrl"].ToString();
            if (context.User.Identity?.IsAuthenticated == true)
            {
                return Results.Redirect(SafeRedirectTarget(returnUrl));
            }

            if (!IsLoopback(context))
            {
                return Results.StatusCode((int)HttpStatusCode.Forbidden);
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Content(AccountPage("This form was stale — your sign-in state changed while it was open. Please submit it again.", false,
                    antiforgery.GetAndStoreTokens(context).RequestToken, returnUrl), "text/html", statusCode: (int)HttpStatusCode.BadRequest);
            }

            var password = form["password"].ToString();
            var confirmation = form["confirmation"].ToString();
            if (password.Length < 14 || !string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                return Results.Content(AccountPage("Use a password of at least 14 characters and enter it the same way twice.", true,
                    antiforgery.GetAndStoreTokens(context).RequestToken, returnUrl), "text/html", statusCode: (int)HttpStatusCode.BadRequest);
            }

            var hash = hasher.HashPassword("PersonalServerManager", password);
            if (!await credentials.TryCreateAsync(hash, context.RequestAborted))
            {
                return Results.Content(AccountPage("Enrollment is already complete. Sign in instead.", false,
                    antiforgery.GetAndStoreTokens(context).RequestToken, returnUrl), "text/html", statusCode: (int)HttpStatusCode.Conflict);
            }

            await SignInAsync(context);
            return Results.Redirect(SafeRedirectTarget(returnUrl));
        }).AllowAnonymous().RequireRateLimiting("account");

        // The permanent login link: a signed token in the URL replays the sign-in
        // from browsers whose cookie jar is per-session (the Hermes Android app's
        // built-in browser asks for the password on every open otherwise).
        app.MapGet("/account/login", async (HttpContext context, AutoLoginTokens autoLogin, string? k, string? to, ILoggerFactory loggerFactory) =>
        {
            var log = loggerFactory.CreateLogger("autologin");
            var diagnostic = $"GET /account/login k={k ?? "(none)"} to={to ?? "(none)"} ua={context.Request.Headers.UserAgent} cookie={context.Request.Headers.Cookie}";
            log.LogInformation("{Diagnostic}", diagnostic);
            autoLogin.AppendDiagnostic(diagnostic);
            if (!string.IsNullOrEmpty(k) && await autoLogin.VerifyAsync(k, context.RequestAborted))
            {
                await SignInAsync(context);
                return Results.Redirect(SafeRedirectTarget(to));
            }

            var target = IsLocalReturnUrl(to ?? string.Empty) ? $"?ReturnUrl={Uri.EscapeDataString(to!)}" : string.Empty;
            return Results.Redirect($"/account{target}");
        }).AllowAnonymous();

        // The same sign-in with the token in the path, for clients that drop the query
        // string when opening links (e.g. some Android link handlers). Any remaining
        // path segments carry the target page.
        app.MapGet("/account/login/{token}/{**rest}", async (HttpContext context, AutoLoginTokens autoLogin, string token, string? rest, ILoggerFactory loggerFactory) =>
        {
            var to = rest is null ? null : "/" + rest;
            var log = loggerFactory.CreateLogger("autologin");
            var diagnostic = $"GET /account/login/{token} (path token) to={to ?? "(none)"} ua={context.Request.Headers.UserAgent} cookie={context.Request.Headers.Cookie}";
            log.LogInformation("{Diagnostic}", diagnostic);
            autoLogin.AppendDiagnostic(diagnostic);
            if (await autoLogin.VerifyAsync(token, context.RequestAborted))
            {
                await SignInAsync(context);
                return Results.Redirect(SafeRedirectTarget(to));
            }

            var target = IsLocalReturnUrl(to ?? string.Empty) ? $"?ReturnUrl={Uri.EscapeDataString(to!)}" : string.Empty;
            return Results.Redirect($"/account{target}");
        }).AllowAnonymous();

        // Show the permanent link from any already-signed-in browser.
        app.MapGet("/account/autologin-link", async (HttpContext context, AutoLoginTokens autoLogin) =>
        {
            var token = await autoLogin.MakeTokenAsync(context.RequestAborted);
            var link = $"{context.Request.Scheme}://{context.Request.Host}/account/login?k={Uri.EscapeDataString(token)}";
            return Results.Content(
                $"""
                <!doctype html>
                <html lang="en"><head><meta charset="utf-8"><title>Permanent login link</title></head>
                <body style="font:16px/1.5 Georgia,serif;margin:40px auto;max-width:560px">
                <h1>Permanent login link</h1>
                <p>Bookmark or open this link to sign in without a password — for browsers whose
                cookie jar is per-session (e.g. the Hermes Android app's built-in browser):</p>
                <p><a href="{link}">{link}</a></p>
                </body></html>
                """, "text/html");
        }).RequireAuthorization();

        app.MapPost("/account/login", async (HttpContext context, IAntiforgery antiforgery, IAdminCredentialStore credentials, IPasswordHasher<string> hasher) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var returnUrl = form["returnUrl"].ToString();

            // A login form can outlive the sign-in it was rendered for (stale tab, form
            // resubmit, second open after the cookie stuck). When the cookie already
            // authenticates, skip the token check and go straight to the target instead
            // of failing on the old, anonymous-user token.
            if (context.User.Identity?.IsAuthenticated == true)
            {
                return Results.Redirect(SafeRedirectTarget(returnUrl));
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Content(AccountPage("This form was stale — your sign-in state changed while it was open. Please sign in again.", false,
                    antiforgery.GetAndStoreTokens(context).RequestToken, returnUrl), "text/html", statusCode: (int)HttpStatusCode.BadRequest);
            }

            var storedHash = await credentials.GetPasswordHashAsync(context.RequestAborted);
            var password = form["password"].ToString();
            if (storedHash is null || hasher.VerifyHashedPassword("PersonalServerManager", storedHash, password) == PasswordVerificationResult.Failed)
            {
                return Results.Content(AccountPage("The password was not accepted.", false,
                    antiforgery.GetAndStoreTokens(context).RequestToken, returnUrl), "text/html", statusCode: (int)HttpStatusCode.Unauthorized);
            }

            await SignInAsync(context);
            return Results.Redirect(SafeRedirectTarget(returnUrl));
        }).AllowAnonymous().RequireRateLimiting("account");

        app.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            // A stale logout form must not crash: just send the user to the sign-in page.
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Redirect("/account");
            }

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/account");
        }).RequireAuthorization();
    }

    private static async Task SignInAsync(HttpContext context)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "owner"), new Claim(ClaimTypes.Name, "Owner")],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    private static bool IsLoopback(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);

    /// <summary>Only local paths may be used as a post-login target; anything else
    /// (empty, absolute, or protocol-relative URLs) falls back to the home page so
    /// the redirect can never leave the app.</summary>
    private static string SafeRedirectTarget(string? value) =>
        value is { } target && IsLocalReturnUrl(target) ? target : "/";

    private static bool IsLocalReturnUrl(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.StartsWith('/') &&
        !value.StartsWith("//", StringComparison.Ordinal) && !value.StartsWith("/\\", StringComparison.Ordinal);

    private static string AccountPage(string? error, bool enrollment, string? token, string? returnUrl = null)
    {
        var encodedError = error is null ? string.Empty : $"<p class=\"error\">{HtmlEncoder.Default.Encode(error)}</p>";
        var encodedToken = HtmlEncoder.Default.Encode(token ?? string.Empty);
        var returnField = IsLocalReturnUrl(returnUrl ?? string.Empty)
            ? $"<input type=\"hidden\" name=\"returnUrl\" value=\"{HtmlEncoder.Default.Encode(returnUrl!)}\">"
            : string.Empty;
        var action = enrollment ? "/account/enroll" : "/account/login";
        var title = enrollment ? "Create your owner password" : "Sign in to your server";
        var fields = enrollment
            ? "<label>Confirm password<input name=\"confirmation\" type=\"password\" autocomplete=\"new-password\" required></label>"
            : string.Empty;
        var submit = enrollment ? "Create account" : "Sign in";

        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}} · Personal Server Manager</title>
            <style>
            :root{color-scheme:light;--ink:#172a2a;--muted:#627574;--line:#cbd6d1;--paper:#f4f4ed;--panel:#fffefa;--accent:#176d62;--alert:#a33d2f}
            *{box-sizing:border-box}body{margin:0;min-height:100vh;display:grid;place-items:center;background:radial-gradient(ellipse at 80% 10%,#dce8df 0,transparent 42%),var(--paper);font:16px/1.5 Georgia,serif;color:var(--ink)}
            main{width:min(440px,calc(100% - 32px));padding:36px;background:var(--panel);border:1px solid var(--line);border-top:5px solid var(--accent);box-shadow:0 18px 48px #132a2414}p{color:var(--muted)}h1{font-size:30px;line-height:1.15;margin:6px 0 24px}.eyebrow{font:700 11px/1.2 system-ui,sans-serif;letter-spacing:1px;text-transform:uppercase;color:var(--accent)}
            label{display:grid;gap:7px;margin:17px 0;font:600 13px system-ui,sans-serif}input{width:100%;padding:12px;border:1px solid var(--line);background:#fff;font:16px system-ui,sans-serif;color:var(--ink)}button{width:100%;padding:13px;border:0;background:var(--accent);color:white;font:700 14px system-ui,sans-serif;cursor:pointer}.error{padding:10px 12px;border-left:3px solid var(--alert);background:#fff0eb;color:var(--alert)}
            </style></head><body><main><div class="eyebrow">Personal Server Manager</div><h1>{{title}}</h1>
            {{(enrollment ? "<p>This one-time setup is available only from the manager PC.</p>" : "<p>Local access · Owner account</p>")}}
            {{(encodedError.Length == 0 ? "" : encodedError)}}
            <form method="post" action="{{action}}"><input type="hidden" name="__RequestVerificationToken" value="{{encodedToken}}">{{returnField}}
            <label>Password<input name="password" type="password" autocomplete="{{(enrollment ? "new-password" : "current-password")}}" required></label>{{fields}}
            <button type="submit">{{submit}}</button></form></main></body></html>
            """;
    }
}