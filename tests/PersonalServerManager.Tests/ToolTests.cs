using System.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalServerManager.Hydrus;
using PersonalServerManager.Llm;
using PersonalServerManager.Management;
using PersonalServerManager.Stash;
using PersonalServerManager.Tools;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class ToolTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("psm-tools-").FullName;
    private readonly JsonToolInstanceStore _store;
    private readonly JsonStashInstanceStore _stashStore;
    private readonly JsonLlmConfigurationStore _llmStore;
    private readonly ToolLlmAccess _llmAccess = new(new FixtureServer("http://0.0.0.0:5290"), new FixtureLifetime());

    public ToolTests()
    {
        foreach (var definition in ToolDefinition.All)
            File.WriteAllText(Path.Combine(_folder, definition.ExecutableName), string.Empty);
        var protection = new EphemeralDataProtectionProvider();
        _store = new(Path.Combine(_folder, "tool-instances.json"));
        _stashStore = new(Path.Combine(_folder, "stash.json"), protection.CreateProtector("test"));
        _llmStore = new(Path.Combine(_folder, "llm.json"), protection.CreateProtector("test"));
    }

    [Fact]
    public async Task StoreRoundTripsInstancesAndRejectsInvalidOnes()
    {
        var managed = CreateManaged(ToolKind.FastStash) with
        { StashInstanceId = Guid.NewGuid(), AutomaticOcrEditor = false, OcrEditorId = Guid.NewGuid(), LlmAlias = "chat", StartWithApp = true };
        var editor = CreateManaged(ToolKind.OcrEditor) with { LlmAlias = "ignored" };
        var external = new ToolInstance(Guid.NewGuid(), ToolKind.OcrEditor, "External", new Uri("http://tools.example:5045"));
        await _store.SaveAsync(managed);
        await _store.SaveAsync(editor);
        await _store.SaveAsync(external);

        var loaded = await _store.GetAllAsync();
        Assert.Equal(managed, loaded.Single(item => item.Id == managed.Id));
        Assert.Null(loaded.Single(item => item.Id == editor.Id).LlmAlias);
        Assert.Equal("http://tools.example:5045/", loaded.Single(item => item.Id == external.Id).BrowserUrl);
        Assert.Equal($"/managed/ocreditor/{editor.Id:D}/", editor.BrowserUrl);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(CreateManaged(ToolKind.FastStash) with { InstallationFolder = _folder + "\\" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(managed with { InstallationFolder = Path.Combine(_folder, "empty") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(managed with { BaseUrl = new Uri("http://192.168.1.2:5765/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(external with { BaseUrl = new Uri("http://user@tools.example/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.UpdateAsync(external with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task FastStashConfigurationFromBeforeOtherToolsIsStillReadable()
    {
        var id = Guid.NewGuid();
        var stashId = Guid.NewGuid();
        await File.WriteAllTextAsync(Path.Combine(_folder, "tool-instances.json"), $$"""
            [{"id":"{{id}}","name":"Normal","baseUrl":"http://127.0.0.1:5765/","installationFolder":"M:\\Tools\\FastStash","port":5765,
              "startWithApp":true,"stashInstanceId":"{{stashId}}","icon":null,"isManaged":true,
              "pathBase":"/managed/faststash/{{id}}","browserUrl":"/managed/faststash/{{id}}/"}]
            """);

        var tool = Assert.Single(await _store.GetAllAsync());
        Assert.Equal(ToolKind.FastStash, tool.Kind);
        Assert.Equal(stashId, tool.StashInstanceId);
        Assert.True(tool.StartWithApp);
        Assert.True(tool.AutomaticOcrEditor);
        Assert.Null(tool.LlmAlias);
    }

    [Fact]
    public async Task CorruptConfigurationIsLeftUntouched()
    {
        var path = Path.Combine(_folder, "tool-instances.json");
        await File.WriteAllTextAsync(path, "not json");
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.GetAllAsync());
        Assert.Equal("not json", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task FastStashLaunchReceivesStashOcrEditorAndLlm()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "stash-win.exe"), string.Empty);
        var stash = new StashInstance(Guid.NewGuid(), "Main", new Uri("http://127.0.0.1:9999/graphql"), new Uri("http://127.0.0.1:9999/"), null, _folder);
        await _stashStore.SaveAsync(stash);
        var llm = new LlmInstance(Guid.NewGuid(), "Local", LlmProvider.OpenAiCompatible, "http://127.0.0.1:1234/v1", "upstream-secret");
        await _llmStore.UpdateAsync(_ => new([llm], [new("chat", llm.Id, "model")]));
        var editor = CreateManaged(ToolKind.OcrEditor);
        await _store.SaveAsync(editor);
        var instance = CreateManaged(ToolKind.FastStash) with { StashInstanceId = stash.Id, LlmAlias = "chat" };
        await _store.SaveAsync(instance);

        var launched = await StartAsync(instance.Id);

        Assert.Equal(Path.Combine(_folder, "FastStash_MudBlazor.exe"), launched.FileName);
        Assert.Equal(_folder, launched.WorkingDirectory);
        Assert.Equal(["--urls", $"http://127.0.0.1:{instance.Port}"], launched.ArgumentList);
        Assert.Equal(instance.PathBase, launched.Environment["PSM_PATH_BASE"]);
        Assert.Equal("http://127.0.0.1:9999/", launched.Environment["PSM_STASH_URL"]);
        Assert.Equal($"/managed/stash/{stash.Id:D}/", launched.Environment["PSM_STASH_BROWSER_URL"]);
        Assert.Equal(editor.BrowserUrl, launched.Environment["PSM_OCR_EDITOR_URL"]);
        Assert.Equal("http://127.0.0.1:5290/api/llm/v1", launched.Environment["PSM_LLM_URL"]);
        Assert.Equal("chat", launched.Environment["PSM_LLM_MODEL"]);
        Assert.Equal(_llmAccess.Key, launched.Environment["PSM_LLM_API_KEY"]);
        Assert.DoesNotContain("upstream-secret", launched.Environment.Values);
    }

    [Fact]
    public async Task UnconnectedFastStashKeepsItsSavedSettings()
    {
        await _store.SaveAsync(new ToolInstance(Guid.NewGuid(), ToolKind.OcrEditor, "Editor", new Uri("http://tools.example:5045/")));
        var instance = CreateManaged(ToolKind.FastStash) with { AutomaticOcrEditor = false };
        await _store.SaveAsync(instance);
        var launched = await StartAsync(instance.Id);
        foreach (var name in new[] { "PSM_STASH_URL", "PSM_OCR_EDITOR_URL", "PSM_LLM_URL" })
            Assert.False(launched.Environment.ContainsKey(name), name);
    }

    [Fact]
    public async Task OcrEditorLaunchesWithoutFastStashConnections()
    {
        var instance = CreateManaged(ToolKind.OcrEditor);
        await _store.SaveAsync(instance);
        var launched = await StartAsync(instance.Id);
        Assert.Equal(Path.Combine(_folder, "OCR_Editor_Standalone.exe"), launched.FileName);
        Assert.Equal(instance.PathBase, launched.Environment["PSM_PATH_BASE"]);
        Assert.False(launched.Environment.ContainsKey("PSM_OCR_EDITOR_URL"));
    }

    [Theory]
    [InlineData("Stash")]
    [InlineData("OCR Editor")]
    [InlineData("LLM")]
    public async Task LaunchFailsWhenAConnectionWasRemoved(string connection)
    {
        var instance = CreateManaged(ToolKind.FastStash);
        instance = connection switch
        {
            "Stash" => instance with { StashInstanceId = Guid.NewGuid() },
            "OCR Editor" => instance with { AutomaticOcrEditor = false, OcrEditorId = Guid.NewGuid() },
            _ => instance with { LlmAlias = "missing" }
        };
        await _store.SaveAsync(instance);
        using var service = CreateService(_ => throw new InvalidOperationException("must not launch"));
        await service.StartInstanceAsync(instance.Id);
        Assert.StartsWith($"The linked {connection}", service.GetStatus(instance.Id).Message);
    }

    [Fact]
    public void AutomaticOcrEditorPrefersAManagedOne()
    {
        var external = new ToolInstance(Guid.NewGuid(), ToolKind.OcrEditor, "A", new Uri("http://tools.example:5045/"));
        var managed = CreateManaged(ToolKind.OcrEditor);
        var fastStash = CreateManaged(ToolKind.FastStash);
        Assert.Equal(managed, fastStash.FindOcrEditor([fastStash, external, managed]));
        Assert.Equal(external, fastStash.FindOcrEditor([fastStash, external]));
        Assert.Null(fastStash.FindOcrEditor([fastStash]));
        Assert.Equal(external, (fastStash with { AutomaticOcrEditor = false, OcrEditorId = external.Id }).FindOcrEditor([external, managed]));
    }

    private async Task<ProcessStartInfo> StartAsync(Guid id)
    {
        ProcessStartInfo? launched = null;
        Process? process = null;
        using var service = CreateService(info =>
        {
            launched = info;
            return process = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p fixture=")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true });
        });
        try
        {
            await service.StartInstanceAsync(id);
            Assert.True(service.GetStatus(id).IsRunning, service.GetStatus(id).Message);
        }
        finally
        {
            if (process is not null && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await service.RemoveInstanceAsync("Tool", id);
        }
        Assert.DoesNotContain(await _store.GetAllAsync(), item => item.Id == id);
        return launched!;
    }

    private ManagedBackendService CreateService(Func<ProcessStartInfo, Process?> launch) => new(_stashStore,
        new JsonHydrusInstanceStore(Path.Combine(_folder, "hydrus.json"), new EphemeralDataProtectionProvider().CreateProtector("test")),
        NullLogger<ManagedBackendService>.Instance, launchProcess: launch, toolStore: _store, llmStore: _llmStore, toolLlmAccess: _llmAccess);

    private ToolInstance CreateManaged(ToolKind kind)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new(Guid.NewGuid(), kind, kind.ToString(), new Uri($"http://127.0.0.1:{port}/"), _folder, port);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class FixtureLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted { get; } = new(true);
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class FixtureServer : IServer
    {
        public FixtureServer(string address)
        {
            var addresses = new ServerAddressesFeature();
            addresses.Addresses.Add(address);
            Features.Set<IServerAddressesFeature>(addresses);
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }
}
