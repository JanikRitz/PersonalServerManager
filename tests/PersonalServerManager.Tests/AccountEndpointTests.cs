using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PersonalServerManager.Security;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class AccountEndpointTests
{
    private const string Password = "correct horse battery staple";

    private sealed class FakeCredentialStore(string? hash) : IAdminCredentialStore
    {
        public string? StoredHash { get; private set; } = hash;

        public Task<string?> GetPasswordHashAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(StoredHash);

        public Task<bool> TryCreateAsync(string passwordHash, CancellationToken cancellationToken = default)
        {
            if (StoredHash is not null)
            {
                return Task.FromResult(false);
            }

            StoredHash = passwordHash;
            return Task.FromResult(true);
        }
    }

    private static async Task<WebApplication> StartAppAsync(IAdminCredentialStore store)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = "Development";
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "PersonalServerManager.Auth.Test";
                options.LoginPath = "/account";
            });
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddRateLimiter(options => options.AddPolicy("account", _ =>
            RateLimitPartition.GetFixedWindowLimiter("test", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromMinutes(1)
            })));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IPasswordHasher<string>, PasswordHasher<string>>();
        builder.Services.AddSingleton(_ => new AutoLoginTokens(Path.Combine(Path.GetTempPath(), "psm-tests-" + Guid.NewGuid().ToString("N"))));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseAntiforgery();
        app.MapAccountEndpoints();
        app.MapGet("/protected", () => "secret page").RequireAuthorization();
        app.MapGet("/hydrus/jobs", () => "hydrus jobs").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private static HttpClient ClientFor(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpClient(new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri(address)
        };
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(match.Success, "The account page must render an antiforgery token.");
        return match.Groups[1].Value;
    }

    /// <summary>Location headers arrive relative from Results.Redirect but absolute
    /// from the cookie challenge; normalize both to path-and-query.</summary>
    private static string LocationPath(HttpResponseHeaders headers)
    {
        var location = headers.Location!;
        return location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
    }

    [Fact]
    public async Task ChallengeRedirectKeepsTheOriginalPage()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore("existing-hash"));
        using var http = ClientFor(app);

        var response = await http.GetAsync("/protected");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account?ReturnUrl=%2Fprotected", LocationPath(response.Headers));
    }

    [Fact]
    public async Task LoginPageCarriesTheReturnUrlAsHiddenField()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore("existing-hash"));
        using var http = ClientFor(app);

        var html = await http.GetStringAsync("/account?ReturnUrl=%2Fhydrus%2Fjobs");

        Assert.Contains("name=\"returnUrl\" value=\"/hydrus/jobs\"", html);
    }

    [Fact]
    public async Task LoginRedirectsBackToTheOriginallyRequestedPage()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account?ReturnUrl=%2Fhydrus%2Fjobs");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", "/hydrus/jobs"),
            new KeyValuePair<string, string>("password", Password)
        });
        var response = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/hydrus/jobs", LocationPath(response.Headers));
        using var destination = await http.GetAsync("/hydrus/jobs");
        Assert.Equal(HttpStatusCode.OK, destination.StatusCode);
    }

    [Fact]
    public async Task LoginWithoutReturnUrlGoesToTheHomePage()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("password", Password)
        });
        var response = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", LocationPath(response.Headers));
    }

    [Theory]
    [InlineData("//evil.example/path")]
    [InlineData("https://evil.example/path")]
    [InlineData("/\\evil.example")]
    public async Task LoginIgnoresNonLocalReturnUrls(string returnUrl)
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", returnUrl),
            new KeyValuePair<string, string>("password", Password)
        });
        var response = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", LocationPath(response.Headers));
    }

    [Fact]
    public async Task FailedLoginKeepsTheReturnUrlForTheRetry()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account?ReturnUrl=%2Fstash%2Fjobs");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", "/stash/jobs"),
            new KeyValuePair<string, string>("password", "wrong password")
        });
        var response = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("name=\"returnUrl\" value=\"/stash/jobs\"", html);
    }

    [Fact]
    public async Task EnrollmentRedirectsBackToTheOriginallyRequestedPage()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(null));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account?ReturnUrl=%2Fllm%2Finstances");
        Assert.Contains("Create your owner password", page);
        Assert.Contains("name=\"returnUrl\" value=\"/llm/instances\"", page);
        var token = ExtractAntiforgeryToken(page);
        var enroll = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", "/llm/instances"),
            new KeyValuePair<string, string>("password", Password),
            new KeyValuePair<string, string>("confirmation", Password)
        });
        var response = await http.PostAsync("/account/enroll", enroll);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/llm/instances", LocationPath(response.Headers));
    }

    [Fact]
    public async Task ResubmittedLoginFormWithAnExistingCookieGoesStraightToTheTarget()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account?ReturnUrl=%2Fbackends");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", "/backends"),
            new KeyValuePair<string, string>("password", Password)
        });
        var first = await http.PostAsync("/account/login", login);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);

        // The same form is resubmitted while the cookie already authenticates
        // (stale tab / second open): its anonymous-user token no longer matches
        // the current user, so validation must not crash the request.
        var resubmit = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.Redirect, resubmit.StatusCode);
        Assert.Equal("/backends", LocationPath(resubmit.Headers));
    }

    [Fact]
    public async Task StaleLoginFormRerendersInsteadOfCrashing()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", "stale-token"),
            new KeyValuePair<string, string>("returnUrl", "/backends"),
            new KeyValuePair<string, string>("password", Password)
        });
        var response = await http.PostAsync("/account/login", login);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("was stale", html);
        Assert.Contains("name=\"returnUrl\" value=\"/backends\"", html);
    }

    [Fact]
    public async Task PermanentLoginLinkSignsInWithoutTypingThePassword()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var page = await http.GetStringAsync("/account?ReturnUrl=%2Fbackends");
        var token = ExtractAntiforgeryToken(page);
        var login = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("returnUrl", "/backends"),
            new KeyValuePair<string, string>("password", Password)
        });
        await http.PostAsync("/account/login", login);

        // Fetch the permanent link from the signed-in browser…
        var linkPage = await http.GetStringAsync("/account/autologin-link");
        var match = Regex.Match(linkPage, "[?&]k=([^\"&<]+)");
        Assert.True(match.Success, "The autologin page must expose a signed token.");

        // …and replay it from a jar-less client: signs in, lands on the target.
        using var stranger = new HttpClient(new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single())
        };
        var replay = await stranger.GetAsync($"/account/login?k={match.Groups[1].Value}&to=/protected");

        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal("/protected", LocationPath(replay.Headers));
        using var destination = await stranger.GetAsync("/protected");
        Assert.Equal(HttpStatusCode.OK, destination.StatusCode);
    }

    [Fact]
    public async Task PermanentLoginLinkRejectsUnknownTokens()
    {
        await using var app = await StartAppAsync(new FakeCredentialStore(
            new PasswordHasher<string>().HashPassword("PersonalServerManager", Password)));
        using var http = ClientFor(app);

        var response = await http.GetAsync("/account/login?k=***");

        if (response.StatusCode == HttpStatusCode.InternalServerError)
        {
            Assert.Fail("GET /account/login threw: " + await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account", LocationPath(response.Headers));
        using var destination = await http.GetAsync("/protected");
        Assert.Equal(HttpStatusCode.Redirect, destination.StatusCode);
        Assert.Equal("/account?ReturnUrl=%2Fprotected", LocationPath(destination.Headers));
    }
}