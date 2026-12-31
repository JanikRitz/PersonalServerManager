using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;
using PersonalServerManager.Components.Pages;
using PersonalServerManager.CreativeWriting;
using PersonalServerManager.Hydrus;
using PersonalServerManager.LocalLibraries;
using PersonalServerManager.Management;
using PersonalServerManager.RandomPlot;
using PersonalServerManager.Search;
using PersonalServerManager.Stash;
using PersonalServerManager.SwarmUI;
using PersonalServerManager.Tools;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class HomeQuickAccessTests
{
    [Fact]
    public async Task LandingPageRendersConfiguredBackendQuickAccessLinks()
    {
        var folder = Directory.CreateTempSubdirectory("psm-home-shortcuts-");
        try
        {
            var stashId = Guid.NewGuid();
            var materialStashId = Guid.NewGuid();
            var emojiStashId = Guid.NewGuid();
            var imageStashId = Guid.NewGuid();
            var swarmId = Guid.NewGuid();
            var calibreId = Guid.NewGuid();
            var comicId = Guid.NewGuid();
            var randomPlotId = Guid.NewGuid();
            var localStore = new FixtureLocalLibraryStore(
            [
                new LocalLibraryInstance(calibreId, "Books", "", LocalLibraryKind.Calibre,
                    new Uri("https://calibre.example:8081/"), "default")
            ]);
            var stashStore = new FixtureStashStore(
            [
                new StashInstance(stashId, "Managed Stash", new Uri("http://127.0.0.1:9999/graphql"),
                    new Uri("http://127.0.0.1:9999/"), null, InstallationFolder: "C:\\Stash"),
                new StashInstance(Guid.NewGuid(), "External Stash", new Uri("https://stash.example/graphql"),
                    new Uri("https://stash.example/"), null),
                new StashInstance(materialStashId, "Material Icon Stash", new Uri("https://material.example/graphql"),
                    new Uri("https://material.example/"), null) { Icon = "Favorite" },
                new StashInstance(emojiStashId, "Emoji Icon Stash", new Uri("https://emoji.example/graphql"),
                    new Uri("https://emoji.example/"), null) { Icon = "🎬" },
                new StashInstance(imageStashId, "Image Icon Stash", new Uri("https://image.example/graphql"),
                    new Uri("https://image.example/"), null) { Icon = "/icons/custom-stash.png" }
            ]);
            var swarmStore = new FixtureSwarmStore(
            [
                new SwarmUIInstance(swarmId, "LAN Swarm", new Uri("http://127.0.0.1:7801/"),
                    SwarmUIInstance.DefaultSearchPaths, InstallationFolder: "C:\\Swarm", ListenOnLocalNetwork: true)
            ]);
            var randomPlotStore = new FixtureRandomPlotStore(
            [
                new RandomPlotInstance(randomPlotId, "Managed Random Plot", new Uri("http://127.0.0.1:5243/"),
                    InstallationFolder: "C:\\RandomPlot")
            ]);
            var cwsId = Guid.NewGuid();
            var cwsStore = new FixtureCwsStore(
            [
                new CwsInstance(cwsId, "Managed Snippets", new Uri("http://127.0.0.1:5163/"),
                    new Uri("http://127.0.0.1:5288/"), true, InstallationFolder: "C:\\Cws")
            ]);
            var comicFolder = Path.Combine(folder.FullName, "comic");
            Directory.CreateDirectory(comicFolder);
            await File.WriteAllTextAsync(Path.Combine(comicFolder, "HydrusComicCompanion.exe"), "");
            var comicService = new ComicCompanionService(Path.Combine(folder.FullName, "comic.json"),
                NullLogger<ComicCompanionService>.Instance);
            await comicService.SaveSettingsAsync(new ComicCompanionSettings(
                new Uri("http://127.0.0.1:8181/"),
                new Uri("http://127.0.0.1:8181/"),
                comicFolder)
            {
                Id = comicId,
                Name = "Managed Comics"
            });

            var html = await RenderHomeAsync(
                stashStore,
                new FixtureHydrusStore([]),
                new FixtureHydrusClient(),
                localStore,
                swarmStore,
                randomPlotStore,
                cwsStore,
                comicService);

            Assert.Contains("source-tile", html);
            Assert.Contains("source-tile-name", html);
            Assert.Contains("aria-label=\"Open Stash: Managed Stash\"", html);
            Assert.Contains($"href=\"/managed/stash/{stashId:D}/\"", html);
            Assert.Contains("aria-label=\"Open Stash: External Stash\"", html);
            Assert.Contains("href=\"https://stash.example/\"", html);
            Assert.Contains("aria-label=\"Open Stash: Material Icon Stash\"", html);
            Assert.Contains("aria-label=\"Open Stash: Emoji Icon Stash\"", html);
            Assert.Contains("src=\"/icons/stash.png\"", html);
            Assert.Contains("src=\"/icons/swarmui.ico\"", html);
            Assert.Contains("src=\"/icons/calibre.svg\"", html);
            Assert.Contains("src=\"/icons/comic.ico\"", html);
            Assert.Contains("src=\"/icons/randomplot.ico\"", html);
            Assert.Contains("src=\"/icons/custom-stash.png\"", html);
            Assert.Contains(SourceIcon.Resolve("Favorite", "/icons/stash.png").Value, html);
            Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode("🎬"), html);
            Assert.Matches("(?s)aria-label=\"Open Stash: Managed Stash\"[^>]*>\\s*<img[^>]*src=\"/icons/stash.png\"[^>]*>\\s*<span[^>]*>Managed Stash</span>", html);
            Assert.Matches("(?s)aria-label=\"Open Stash: Material Icon Stash\"[^>]*>\\s*<svg[^>]*>.*?</svg>\\s*<span[^>]*>Material Icon Stash</span>", html);
            Assert.Contains(">Managed Stash</span>", html);
            Assert.Contains(">LAN Swarm</span>", html);
            Assert.Contains(">Books</span>", html);
            Assert.Contains(">Managed Comics</span>", html);
            Assert.Contains(">Managed Random Plot</span>", html);
            Assert.Contains("aria-label=\"Open SwarmUI: LAN Swarm\"", html);
            Assert.Contains("href=\"http://manager.example:7801/\"", html);
            Assert.Contains("aria-label=\"Open Calibre: Books\"", html);
            Assert.Contains("href=\"https://calibre.example:8081/#library_id=default&amp;panel=book_list\"", html);
            Assert.Contains("aria-label=\"Open Comic Companion: Managed Comics\"", html);
            Assert.Contains($"href=\"/managed/comiccompanion/{comicId:D}/\"", html);
            Assert.Contains("aria-label=\"Open Random Plot Generator: Managed Random Plot\"", html);
            Assert.Contains($"href=\"/managed/randomplot/{randomPlotId:D}/\"", html);
            Assert.Contains("aria-label=\"Open Creative Writing Snippets: Managed Snippets\"", html);
            Assert.Contains($"href=\"/managed/cws/{cwsId:D}/\"", html);
            Assert.Contains("src=\"/icons/cws.ico\"", html);
            Assert.Contains(">Managed Snippets</span>", html);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task UploadedIconPathRendersOnTheMatchingQuickAccessTile()
    {
        var imagePath = $"/uploads/{Guid.NewGuid():D}.png";
        var html = await RenderHomeAsync(
            new FixtureStashStore(
            [
                new StashInstance(Guid.NewGuid(), "Uploaded Icon Stash", new Uri("https://stash.example/graphql"),
                    new Uri("https://stash.example/"), null) { Icon = imagePath }
            ]),
            new FixtureHydrusStore([]),
            new FixtureHydrusClient(),
            new FixtureLocalLibraryStore([]),
            new FixtureSwarmStore([]),
            new FixtureRandomPlotStore([]),
            new FixtureCwsStore([]),
            comicCompanion: null);

        Assert.Matches($"(?s)aria-label=\"Open Stash: Uploaded Icon Stash\"[^>]*>\\s*<img[^>]*src=\"{imagePath}\"[^>]*>\\s*<span[^>]*>Uploaded Icon Stash</span>", html);
    }

    [Fact]
    public async Task ExternalCalibreLibraryTileRendersItsCustomLibraryIcon()
    {
        var library = new LocalLibraryInstance(Guid.NewGuid(), "Remote Books", "", LocalLibraryKind.Calibre,
            new Uri("https://calibre.example:8081/"), "default")
        {
            LibraryIcons = ["/icons/remote-books.png"]
        };
        var html = await RenderHomeAsync(
            new FixtureStashStore([]),
            new FixtureHydrusStore([]),
            new FixtureHydrusClient(),
            new FixtureLocalLibraryStore([library]),
            new FixtureSwarmStore([]),
            new FixtureRandomPlotStore([]),
            new FixtureCwsStore([]),
            comicCompanion: null);
        var href = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(
            "https://calibre.example:8081/#library_id=default&panel=book_list");

        Assert.Matches($"(?s)<a class=\"source-tile\" href=\"{System.Text.RegularExpressions.Regex.Escape(href)}\"[^>]*>\\s*<img[^>]*src=\"/icons/remote-books.png\"[^>]*>",
            html);
    }

    [Fact]
    public async Task BackendsWithoutAWebUiDoNotRenderShortcutsOrEmptyState()
    {
        var html = await RenderHomeAsync(
            new FixtureStashStore([]),
            new FixtureHydrusStore([]),
            new FixtureHydrusClient(),
            new FixtureLocalLibraryStore(
            [
                new LocalLibraryInstance(Guid.NewGuid(), "Notes", "C:\\Notes", LocalLibraryKind.Notes),
                new LocalLibraryInstance(Guid.NewGuid(), "Stopped Calibre", "C:\\Books", LocalLibraryKind.Calibre)
            ]),
            new FixtureSwarmStore([]),
            new FixtureRandomPlotStore([]),
            new FixtureCwsStore([]),
            comicCompanion: null);

        Assert.DoesNotContain("source-tile", html);
        Assert.DoesNotContain("No backends connected.", html);
    }

    [Fact]
    public async Task ConfiguredQuickAccessLinksDisappearAfterSearchRuns()
    {
        var stashId = Guid.NewGuid();
        var html = await RenderHomeAsync(
            new FixtureStashStore(
            [
                new StashInstance(stashId, "Searchable Stash", new Uri("http://stash.example/graphql"),
                    new Uri("https://stash.example/"), null)
            ]),
            new FixtureHydrusStore([]),
            new FixtureHydrusClient(),
            new FixtureLocalLibraryStore([]),
            new FixtureSwarmStore([]),
            new FixtureRandomPlotStore([]),
            new FixtureCwsStore([]),
            comicCompanion: null,
            query: "some title");

        Assert.Contains("Results", html);
        Assert.DoesNotContain("source-tile", html);
        Assert.DoesNotContain($"Open Stash: Searchable Stash", html);
    }

    [Fact]
    public async Task ToolsRenderInTheirOwnAreaBelowBackends()
    {
        var toolId = Guid.NewGuid();
        var html = await RenderHomeAsync(
            new FixtureStashStore(
            [
                new StashInstance(Guid.NewGuid(), "Main Stash", new Uri("https://stash.example/graphql"),
                    new Uri("https://stash.example/"), null)
            ]),
            new FixtureHydrusStore([]),
            new FixtureHydrusClient(),
            new FixtureLocalLibraryStore([]),
            new FixtureSwarmStore([]),
            new FixtureRandomPlotStore([]),
            new FixtureCwsStore([]),
            comicCompanion: null,
            tools:
            [
                new ToolInstance(toolId, ToolKind.FastStash, "Captions", new Uri("http://127.0.0.1:5765/"), "C:\\FastStash"),
                new ToolInstance(Guid.NewGuid(), ToolKind.OcrEditor, "Boxes", new Uri("http://ocr.example:5045/"))
            ]);

        var backends = html.IndexOf("aria-label=\"Open backends\"", StringComparison.Ordinal);
        var tools = html.IndexOf("aria-label=\"Open tools\"", StringComparison.Ordinal);
        var tile = html.IndexOf("aria-label=\"Open FastStash: Captions\"", StringComparison.Ordinal);
        Assert.True(backends >= 0 && backends < tools && tools < tile);
        Assert.Contains($"href=\"/managed/faststash/{toolId:D}/\"", html);
        Assert.Contains("src=\"/icons/faststash.ico\"", html);
        Assert.Contains("href=\"http://ocr.example:5045/\"", html);
        Assert.Contains("aria-label=\"Open OCR Editor: Boxes\"", html);
    }

    private static async Task<string> RenderHomeAsync(
        IStashInstanceStore stashStore,
        IHydrusInstanceStore hydrusStore,
        IHydrusClient hydrusClient,
        ILocalLibraryStore localStore,
        ISwarmUIInstanceStore swarmStore,
        IRandomPlotInstanceStore randomPlotStore,
        ICwsInstanceStore cwsStore,
        ComicCompanionService? comicCompanion,
        string? query = null,
        IReadOnlyList<ToolInstance>? tools = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddAntiforgery();
        services.AddSupplyValueFromQueryProvider();
        services.AddSingleton(stashStore);
        services.AddSingleton(hydrusStore);
        services.AddSingleton(hydrusClient);
        services.AddSingleton(localStore);
        services.AddSingleton(swarmStore);
        services.AddSingleton(randomPlotStore);
        services.AddSingleton(cwsStore);
        services.AddSingleton<IToolInstanceStore>(new FixtureToolStore(tools ?? []));
        services.AddSingleton(new LibrarySearchService(new FixtureStashClient(), hydrusClient));
        services.AddSingleton(comicCompanion ?? new ComicCompanionService(
            Path.Combine(Path.GetTempPath(), $"psm-empty-comic-{Guid.NewGuid():N}.json"),
            NullLogger<ComicCompanionService>.Instance));
        services.AddSingleton(new ManagedCalibreServer(
            Path.Combine(Path.GetTempPath(), $"psm-empty-calibre-{Guid.NewGuid():N}.json"),
            localStore,
            NullLogger<ManagedCalibreServer>.Instance));
        services.AddSingleton<NavigationManager>(new FixtureNavigationManager(query));
        services.AddSingleton<INavigationInterception, FixtureNavigationInterception>();
        services.AddSingleton<IScrollToLocationHash, FixtureScrollToLocationHash>();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["AppAssembly"] = typeof(Home).Assembly,
                ["Found"] = (RenderFragment<RouteData>)(routeData => builder =>
                {
                    builder.OpenComponent<RouteView>(0);
                    builder.AddAttribute(1, nameof(RouteView.RouteData), routeData);
                    builder.CloseComponent();
                }),
                ["NotFound"] = (RenderFragment)(builder => builder.AddContent(0, "Not found"))
            });
            return (await renderer.RenderComponentAsync<Router>(parameters)).ToHtmlString();
        });
    }

    private sealed class FixtureNavigationManager : NavigationManager
    {
        public FixtureNavigationManager(string? query)
        {
            var uri = query is null
                ? "https://manager.example/"
                : $"https://manager.example/?q={System.Uri.EscapeDataString(query)}";
            Initialize("https://manager.example/", uri);
        }
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class FixtureNavigationInterception : INavigationInterception
    {
        public Task EnableNavigationInterceptionAsync() => Task.CompletedTask;
    }

    private sealed class FixtureScrollToLocationHash : IScrollToLocationHash
    {
        public Task RefreshScrollPositionForHash(string locationAbsolute) => Task.CompletedTask;
    }

    private sealed class FixtureStashStore(IReadOnlyList<StashInstance> instances) : IStashInstanceStore
    {
        public Task<IReadOnlyList<StashInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(StashInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureHydrusStore(IReadOnlyList<HydrusInstance> instances) : IHydrusInstanceStore
    {
        public Task<IReadOnlyList<HydrusInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(HydrusInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureLocalLibraryStore(IReadOnlyList<LocalLibraryInstance> instances) : ILocalLibraryStore
    {
        public Task<IReadOnlyList<LocalLibraryInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(LocalLibraryInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureSwarmStore(IReadOnlyList<SwarmUIInstance> instances) : ISwarmUIInstanceStore
    {
        public Task<IReadOnlyList<SwarmUIInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(SwarmUIInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureRandomPlotStore(IReadOnlyList<RandomPlotInstance> instances) : IRandomPlotInstanceStore
    {
        public Task<IReadOnlyList<RandomPlotInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(RandomPlotInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateAsync(RandomPlotInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureCwsStore(IReadOnlyList<CwsInstance> instances) : ICwsInstanceStore
    {
        public Task<IReadOnlyList<CwsInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(CwsInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateAsync(CwsInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureToolStore(IReadOnlyList<ToolInstance> instances) : IToolInstanceStore
    {
        public Task<IReadOnlyList<ToolInstance>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(instances);
        public Task SaveAsync(ToolInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateAsync(ToolInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FixtureHydrusClient : IHydrusClient
    {
        public Task<HydrusObservation> ObserveAsync(HydrusInstance instance, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<HydrusFile>> SearchAsync(HydrusInstance instance, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HydrusFile>>([]);
        public Task<string> OpenSearchAsync(HydrusInstance instance, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class FixtureStashClient : IStashGraphQlClient
    {
        public Task<IReadOnlyList<StashSearchResult>> SearchAsync(
            StashInstance instance,
            StashSearchKind kind,
            string query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StashSearchResult>>([]);

        public Task<StashObservation> ObserveAsync(StashInstance instance, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
