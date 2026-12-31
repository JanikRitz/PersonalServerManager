using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using MudBlazor.Services;
using PersonalServerManager.Components;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using PersonalServerManager.Security;
using PersonalServerManager.Stash;
using PersonalServerManager.Hydrus;
using PersonalServerManager.Search;
using PersonalServerManager.LocalLibraries;
using PersonalServerManager.Management;
using PersonalServerManager.SwarmUI;
using PersonalServerManager.Feeds;
using PersonalServerManager.Covers;
using PersonalServerManager.CreativeWriting;
using PersonalServerManager.RandomPlot;
using PersonalServerManager.Tools;
using PersonalServerManager.Llm;
using Yarp.ReverseProxy.Forwarder;
using PersonalServerManager;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(
    category: null,
    level: LogLevel.Warning);
builder.Logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(
    category: "Microsoft.Hosting.Lifetime",
    level: LogLevel.Information);
builder.Logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(
    category: "autologin",
    level: LogLevel.Information);
var allowInsecureHttp = builder.Configuration.GetValue<bool>("NetworkAccess:AllowInsecureHttp");

// Add MudBlazor services
builder.Services.AddMudServices();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "PersonalServerManager.Auth";
        options.Cookie.HttpOnly = true;
        // Lax, not Strict: the Hermes Android app's GeckoView browser opens links
        // from an external initiator, and Gecko withholds Strict cookies on
        // top-level navigations whose initiator is cross-site — the sign-in
        // cookie then never survives the redirect. Lax sends on top-level
        // navigations (all we do) and is accepted by every client jar.
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/account";
        options.SlidingExpiration = true;
        // A home-server cookie, not a banking session: 30 days with sliding
        // expiration keeps phones and the app browser signed in across days
        // instead of asking for the password every morning (was 8h).
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery();
builder.Services.AddHttpForwarder();
builder.Services.AddSingleton<IPasswordHasher<string>, PasswordHasher<string>>();

var dataDirectory = Environment.GetEnvironmentVariable("PSM_DATA_DIRECTORY");
if (string.IsNullOrWhiteSpace(dataDirectory))
{
    dataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PersonalServerManager");
}

Directory.CreateDirectory(dataDirectory);
builder.Services.AddSingleton(new TileImageStore(dataDirectory));
if (!OperatingSystem.IsWindows())
{
    throw new PlatformNotSupportedException("Personal Server Manager currently requires Windows DPAPI for protected local data.");
}

builder.Services.AddDataProtection()
    .SetApplicationName("PersonalServerManager")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")))
    .ProtectKeysWithDpapi();
builder.Services.AddSingleton<IStashInstanceStore>(services => new JsonStashInstanceStore(
    Path.Combine(dataDirectory, "stash-instances.json"),
    services.GetRequiredService<IDataProtectionProvider>().CreateProtector("StashApiKey.v1")));
builder.Services.AddSingleton<IAdminCredentialStore>(services => new JsonAdminCredentialStore(
    Path.Combine(dataDirectory, "owner-password.dat"),
    services.GetRequiredService<IDataProtectionProvider>().CreateProtector("OwnerPasswordHash.v1")));
builder.Services.AddSingleton(_ => new AutoLoginTokens(dataDirectory));
builder.Services.AddHttpClient<IStashGraphQlClient, StashGraphQlClient>(client =>
    client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<StashJobState>();
builder.Services.AddSingleton<IHydrusClient>(_ => new HydrusClient());
builder.Services.AddSingleton<IHydrusInstanceStore>(services => new JsonHydrusInstanceStore(
    Path.Combine(dataDirectory, "hydrus-instances.json"),
    services.GetRequiredService<IDataProtectionProvider>().CreateProtector("HydrusApiKey.v1")));
builder.Services.AddSingleton<ISwarmUIClient>(_ => new SwarmUIClient());
builder.Services.AddSingleton<SwarmUICoverGenerator>(_ => new SwarmUICoverGenerator());
builder.Services.AddSingleton<ILlmConfigurationStore>(services => new JsonLlmConfigurationStore(
    Path.Combine(dataDirectory, "llm-instances.json"),
    services.GetRequiredService<IDataProtectionProvider>().CreateProtector("LlmUpstreamKey.v1"),
    dataDirectory));
builder.Services.AddLlmGateway();
builder.Services.AddSingleton<ManagedLlmService>();
builder.Services.AddSingleton<ILlmInstanceLifecycle>(services => services.GetRequiredService<ManagedLlmService>());
builder.Services.AddHostedService(services => services.GetRequiredService<ManagedLlmService>());
builder.Services.AddSingleton(services => new CoverPromptService(Path.Combine(dataDirectory, "cover-prompt-settings.json"),
    gateway: services.GetRequiredService<LlmGateway>(), llmStore: services.GetRequiredService<ILlmConfigurationStore>()));
builder.Services.AddSingleton(_ => new CoverPresetStore(Path.Combine(dataDirectory, "cover-presets.json")));
builder.Services.AddSingleton<CalibreCoverWriter>();
builder.Services.AddSingleton<ISwarmUIInstanceStore>(_ => new JsonSwarmUIInstanceStore(
    Path.Combine(dataDirectory, "swarmui-instances.json")));
builder.Services.AddSingleton<IFeedStore>(_ => new JsonFeedStore(Path.Combine(dataDirectory, "feeds.json")));
builder.Services.AddTransient<FeedService>();
builder.Services.AddTransient<LibrarySearchService>();
builder.Services.AddSingleton<ILocalLibraryStore>(_ => new JsonLocalLibraryStore(
    Path.Combine(dataDirectory, "local-libraries.json")));
builder.Services.AddSingleton(services => new ManagedCalibreServer(Path.Combine(dataDirectory, "calibre-server.json"),
    services.GetRequiredService<ILocalLibraryStore>(), services.GetRequiredService<ILogger<ManagedCalibreServer>>()));
builder.Services.AddHostedService(services => services.GetRequiredService<ManagedCalibreServer>());
builder.Services.AddSingleton<IRandomPlotInstanceStore>(_ => new JsonRandomPlotInstanceStore(Path.Combine(dataDirectory, "randomplot-instances.json")));
builder.Services.AddHttpClient<IRandomPlotClient, RandomPlotClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
builder.Services.AddSingleton<ICwsInstanceStore>(_ => new JsonCwsInstanceStore(Path.Combine(dataDirectory, "cws-instances.json")));
builder.Services.AddHttpClient<ICwsClient, CwsClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
var toolsPath = Path.Combine(dataDirectory, "tool-instances.json");
var previousToolsPath = Path.Combine(dataDirectory, "faststash-instances.json");
if (!File.Exists(toolsPath) && File.Exists(previousToolsPath)) File.Copy(previousToolsPath, toolsPath);
builder.Services.AddSingleton<IToolInstanceStore>(_ => new JsonToolInstanceStore(toolsPath));
builder.Services.AddSingleton(services => new ManagedBackendService(
    services.GetRequiredService<IStashInstanceStore>(), services.GetRequiredService<IHydrusInstanceStore>(),
    services.GetRequiredService<ILogger<ManagedBackendService>>(), services.GetRequiredService<ISwarmUIInstanceStore>(),
    randomPlotStore: services.GetRequiredService<IRandomPlotInstanceStore>(), randomPlotDataRoot: Path.Combine(dataDirectory, "randomplot"),
    cwsStore: services.GetRequiredService<ICwsInstanceStore>(), toolStore: services.GetRequiredService<IToolInstanceStore>(),
    llmStore: services.GetRequiredService<ILlmConfigurationStore>(), toolLlmAccess: services.GetRequiredService<ToolLlmAccess>()));
builder.Services.AddHostedService(services => services.GetRequiredService<ManagedBackendService>());
builder.Services.AddComicCompanion(dataDirectory);
builder.Services.AddHttpClient<ComicCompanionClient>(client => client.Timeout = TimeSpan.FromSeconds(8))
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
builder.Services.AddSingleton<NotesGitSyncService>();
builder.Services.AddHostedService(services => services.GetRequiredService<NotesGitSyncService>());
builder.Services.AddSingleton<LocalLibraryClient>();
builder.Services.AddHttpClient<PreviewService>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
builder.Services.AddHttpClient<HydrusClientMedia>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
builder.Services.AddHttpClient<SwarmUIMedia>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(PreviewService.CreateHttpHandler);
builder.Services.AddHttpClient<StashMedia>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(StashMedia.CreateHttpHandler);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.ForwardLimit = 1;

    var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
    foreach (var value in knownProxies)
    {
        if (!System.Net.IPAddress.TryParse(value, out var address))
        {
            throw new InvalidOperationException($"ForwardedHeaders:KnownProxies contains an invalid IP address: {value}");
        }

        options.KnownProxies.Add(address);
    }
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("account", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            AutoReplenishment = true,
            PermitLimit = 10,
            QueueLimit = 0,
            Window = TimeSpan.FromMinutes(1)
        }));
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseForwardedHeaders();
if (!allowInsecureHttp)
{
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    if (!allowInsecureHttp &&
        (context.Connection.RemoteIpAddress is not { } address || !System.Net.IPAddress.IsLoopback(address)))
    {
        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("HTTPS is required for non-loopback access.");
            return;
        }
    }

    await next();
});

app.UseAuthentication();
app.UseAuthorization();
app.UseWebSockets();
app.UseRateLimiter();

app.UseAntiforgery();
app.MapAccountEndpoints();
app.MapLlmEndpoints();
app.MapPreviewEndpoints();
app.MapLocalLibraryEndpoints();
app.MapManagedServiceProxy();
app.MapStashMediaEndpoints();
app.MapTileImageEndpoints();
app.MapGet("/media/hydrus/{instanceId:guid}/{fileId:long}",
    (Guid instanceId, long fileId, HydrusClientMedia media, HttpContext context) => media.ServeAsync(instanceId, fileId, context))
    .RequireAuthorization();
app.MapGet("/media/swarmui/{instanceId:guid}/file",
    (Guid instanceId, string? path, SwarmUIMedia media, HttpContext context) => media.ServeAsync(instanceId, path, false, context))
    .RequireAuthorization();
app.MapGet("/media/swarmui/{instanceId:guid}/preview",
    (Guid instanceId, string? path, SwarmUIMedia media, HttpContext context) => media.ServeAsync(instanceId, path, true, context))
    .RequireAuthorization();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

app.Run();
