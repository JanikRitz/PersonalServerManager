using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalServerManager.Llm;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class ManagedLlmServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Directory.GetCurrentDirectory(), ".managed-llm-tests-" + Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task TypedLlamaArgumentsCannotInjectFlagsAndReadinessIsSeparate()
    {
        var instance = Instance();
        instance = instance with { Launch = instance.Launch! with
        {
            ModelId = "model --host 0.0.0.0", ContextSize = 4096, CacheType = "q8_0",
            Parallel = 2, ProjectorPath = ModelFile()
        }};
        ProcessStartInfo? captured = null;
        using var service = Service(new(instance), info => { captured = info; return Sleeper(); });
        try
        {
            await service.StartAsync(instance.Id);
            Assert.True(service.GetStatus(instance.Id).IsRunning);
            Assert.False((await service.ObserveAsync(instance)).IsReady);
            Assert.NotNull(captured);
            Assert.False(captured.UseShellExecute);
            Assert.Empty(captured.Arguments);
            var args = captured.ArgumentList.ToArray();
            Assert.Equal("127.0.0.1", args[Array.IndexOf(args, "--host") + 1]);
            Assert.Equal(instance.Launch!.ModelId, args[Array.IndexOf(args, "--alias") + 1]);
            Assert.Equal("4096", args[Array.IndexOf(args, "--ctx-size") + 1]);
            Assert.Equal("q8_0", args[Array.IndexOf(args, "--cache-type-v") + 1]);
            Assert.Equal("2", args[Array.IndexOf(args, "--parallel") + 1]);
            Assert.Contains("--mmproj", args);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrataUsesForegroundProfileAndIsolatedStateWithoutCleanup(bool explicitComponentsAndKey)
    {
        var script = Path.Combine(_root, "strata.py");
        await File.WriteAllTextAsync(script, "");
        var configPath = Path.Combine(_root, "original-runconfig.json");
        const string originalConfig = """{"exe":"component:strata-inkling","log":"original.log","extra":{"value":true}}""";
        await File.WriteAllTextAsync(configPath, originalConfig);
        var components = explicitComponentsAndKey
            ? Directory.CreateDirectory(Path.Combine(_root, "selected-components")).FullName : "";
        var instance = Instance();
        instance = instance with { Provider = LlmProvider.Strata, ApiKey = explicitComponentsAndKey ? "fixture-key" : null,
            Launch = instance.Launch! with
        {
            StrataScriptPath = script, StrataConfigPath = configPath, WorkingDirectory = _root,
            StrataComponentsDirectory = components
        }};
        ProcessStartInfo? captured = null;
        using var service = Service(new(instance), info => { captured = info; return Sleeper(); });
        try
        {
            await service.StartAsync(instance.Id);
            var state = captured!.Environment["STRATA_DATA_DIR"]!;
            var copiedProfile = Path.Combine(state, "runconfig.json");
            Assert.Equal(new[] { script, "serve", "--profile", copiedProfile,
                "--host", "127.0.0.1", "--port", instance.Launch.Port.ToString(), "--shutdown-timeout", "2", "--offline" },
                captured.ArgumentList);
            Assert.Equal("1", captured.Environment["STRATA_KEEP_LEFTOVERS"]);
            Assert.Equal("1", captured.Environment["STRATA_NO_PATH"]);
            Assert.Equal(explicitComponentsAndKey ? components : Path.Combine(state, "components"),
                captured.Environment["STRATA_COMPONENTS_DIR"]);
            Assert.Equal(Path.Combine(state, "tmp"), captured.Environment["TEMP"]);
            Assert.Equal(captured.Environment["TEMP"], captured.Environment["TMP"]);
            Assert.StartsWith(state, captured.Environment["APPDATA"]);
            Assert.StartsWith(state, captured.Environment["LOCALAPPDATA"]);
            if (explicitComponentsAndKey) Assert.Equal("fixture-key", captured.Environment["STRATA_API_KEY"]);
            else Assert.False(captured.Environment.ContainsKey("STRATA_API_KEY"));
            Assert.Equal(originalConfig, await File.ReadAllTextAsync(configPath));
            var copied = JsonNode.Parse(await File.ReadAllTextAsync(copiedProfile))!.AsObject();
            Assert.Equal(Path.Combine(state, "engine.log"), copied["log"]!.GetValue<string>());
            copied["log"] = "original.log";
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(originalConfig), copied));
            Assert.Contains(instance.Id.ToString("N"), captured.Environment[
                OperatingSystem.IsWindows() ? "LOCALAPPDATA" : "XDG_STATE_HOME"]!);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task LegacyArgumentsAndWorkingDirectoryArePreservedExactly()
    {
        const string raw = "  --custom \"a b\" --host 0.0.0.0  ";
        var instance = Instance();
        instance = instance with { Provider = LlmProvider.OpenAiCompatible,
            Launch = instance.Launch! with { LegacyArguments = raw, WorkingDirectory = _root } };
        ProcessStartInfo? captured = null;
        using var service = Service(new(instance), info => { captured = info; return Sleeper(); });
        try
        {
            await service.StartAsync(instance.Id);
            Assert.Equal(raw, captured!.Arguments);
            Assert.Equal(_root, captured.WorkingDirectory);
            Assert.Empty(captured.ArgumentList);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ConcurrentSameGroupStartsAreExclusiveAndDifferentGroupsCanRun()
    {
        var first = Instance() with { Name = "First" };
        var second = Instance() with { Name = "Second" };
        var third = Instance() with { GpuGroup = "gpu-1" };
        using var service = Service(new(first, second, third), _ => Sleeper());
        try
        {
            var results = await Task.WhenAll(new[] { first, second }.Select(async item =>
            {
                try { await service.StartAsync(item.Id); return true; }
                catch (InvalidOperationException exception) { Assert.Contains("reserved by", exception.Message); return false; }
            }));
            Assert.Single(results, result => result);
            await service.StartAsync(third.Id);
            Assert.True(service.GetStatus(third.Id).IsRunning);
            var winner = service.GetStatus(first.Id).IsRunning ? first : second;
            var loser = winner == first ? second : first;
            await service.StopInstanceAsync(winner.Id);
            await service.StartAsync(loser.Id);
            Assert.True(service.GetStatus(loser.Id).IsRunning);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task OccupiedPortIsRejectedWithoutAdoptingOrStoppingListener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var instance = Instance();
        instance = instance with { Launch = instance.Launch! with { Port = ((IPEndPoint)listener.LocalEndpoint).Port },
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1" };
        var launched = false;
        using var service = Service(new(instance), _ => { launched = true; return Sleeper(); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(instance.Id));
        Assert.Contains("occupied", error.Message);
        Assert.False(launched);
        await service.StopInstanceAsync(instance.Id);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task EditingAndRemovingRequireStopAndRemovalUpdatesAliasesAtomically()
    {
        var instance = Instance();
        var store = new Store(instance)
        {
            Configuration = new([instance], [new("cover", instance.Id, "model")], "cover")
        };
        using var service = Service(store, _ => Sleeper());
        try
        {
            await service.StartAsync(instance.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveInstanceAsync(instance with { Name = "Changed" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveInstanceAsync(instance.Id));
            await service.StopInstanceAsync(instance.Id);
            await service.SaveInstanceAsync(instance with { Name = "Changed" },
                [new("updated", instance.Id, "new-model")]);
            Assert.Equal("updated", Assert.Single(store.Configuration.Aliases).Name);
            await service.RemoveInstanceAsync(instance.Id);
            Assert.Empty(store.Configuration.Instances);
            Assert.Empty(store.Configuration.Aliases);
            Assert.Equal("cover", store.Configuration.CoverAlias);
            Assert.Equal(2, store.Updates);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EditingExistingExternalInstanceWithSameAliasesReplacesRatherThanDuplicates()
    {
        var protector = new EphemeralDataProtectionProvider().CreateProtector("lifecycle-edit-test");
        var path = Path.Combine(_root, "external-inventory.json");
        var store = new JsonLlmConfigurationStore(path, protector);
        var instances = Enumerable.Range(1, 3).Select(index => new LlmInstance(
            Guid.NewGuid(), $"External {index}", LlmProvider.OpenAiCompatible,
            $"http://127.0.0.1:{8100 + index}/v1")).ToArray();
        var aliases = instances.Select((instance, index) =>
            new LlmModelAlias($"alias-{index}", instance.Id, $"model-{index}")).ToArray();
        await store.UpdateAsync(_ => new(instances, aliases, aliases[1].Name));
        using var service = new ManagedLlmService(store, NullLogger<ManagedLlmService>.Instance);
        var edited = instances[1] with { Name = "Renamed external" };
        for (var attempt = 0; attempt < 2; attempt++)
            await service.SaveInstanceAsync(edited, [aliases[1]]);

        var saved = await new JsonLlmConfigurationStore(path, protector).GetAsync();
        Assert.Equal(3, saved.Instances.Count);
        Assert.Equal(3, saved.Aliases.Count);
        Assert.Equal(edited, Assert.Single(saved.Instances, item => item.Id == edited.Id));
        Assert.Equal(aliases[1], Assert.Single(saved.Aliases, alias => alias.InstanceId == edited.Id));
        Assert.Equal(aliases[1].Name, saved.CoverAlias);
        Assert.Contains(instances[0], saved.Instances);
        Assert.Contains(instances[2], saved.Instances);
        Assert.Contains(aliases[0], saved.Aliases);
        Assert.Contains(aliases[2], saved.Aliases);
    }

    [Fact]
    public async Task AutostartContinuesAfterInvalidConfigurationAndGpuConflict()
    {
        var bad = Instance();
        bad = bad with { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Launch = bad.Launch! with { ExecutablePath = Path.Combine(_root, "missing.exe"), StartWithApp = true } };
        var good = Instance();
        good = good with { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Launch = good.Launch! with { StartWithApp = true } };
        var conflict = Instance();
        conflict = conflict with { Id = Guid.Parse("00000000-0000-0000-0000-000000000003"),
            Launch = conflict.Launch! with { StartWithApp = true } };
        var independent = Instance();
        independent = independent with { GpuGroup = null, Launch = independent.Launch! with { StartWithApp = true } };
        var stopped = Instance();
        using var service = Service(new(conflict, stopped, bad, independent, good), _ => Sleeper());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => service.GetStatus(independent.Id).IsRunning);
            Assert.Contains("Could not start", service.GetStatus(bad.Id).Message);
            Assert.True(service.GetStatus(good.Id).IsRunning);
            Assert.Contains("reserved by", service.GetStatus(conflict.Id).Message);
            Assert.False(service.GetStatus(stopped.Id).IsRunning);
        }
        finally { await service.StopAsync(CancellationToken.None); }
        Assert.False(service.GetStatus(good.Id).IsRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(good.Id));
    }

    [Fact]
    public async Task UnexpectedExitIsVisibleAndReleasesGpuGroup()
    {
        var first = Instance();
        var second = Instance();
        using var service = Service(new(first, second), _ => Process.Start(new ProcessStartInfo(
            NativeExecutable(), OperatingSystem.IsWindows() ? "-NoProfile -NonInteractive -Command exit" : "0")
            { UseShellExecute = false, CreateNoWindow = true }));
        await service.StartAsync(first.Id);
        await WaitUntilAsync(() => !service.GetStatus(first.Id).IsRunning);
        Assert.Contains("Exited", service.GetStatus(first.Id).Message);
        try { await service.StartAsync(second.Id); }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task NativeScriptLauncherIsRejectedBeforeLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = Path.Combine(_root, "launcher.cmd");
        await File.WriteAllTextAsync(script, "");
        var instance = Instance() with { Launch = Settings() with { ExecutablePath = script } };
        using var service = Service(new(instance), _ => throw new Exception("Must not launch"));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartAsync(instance.Id));
        Assert.False(service.GetStatus(instance.Id).IsRunning);
    }

    [Fact]
    public async Task StopTerminatesOwnedEngineChildrenButLeavesUnrelatedProcessAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var instance = Instance();
        var childFile = Path.Combine(_root, "child.pid");
        using var unrelated = Sleeper();
        Process? child = null;
        instance = instance with { Launch = instance.Launch! with
        {
            LegacyArguments = "-NoProfile -NonInteractive -Command \"$p = Start-Process -FilePath " +
                $"'{NativeExecutable()}' -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 90' " +
                $"-PassThru; Set-Content -LiteralPath '{childFile.Replace("'", "''")}' -Value $p.Id; Start-Sleep -Seconds 90\""
        }};
        using var service = Service(new(instance));
        try
        {
            await service.StartAsync(instance.Id);
            await WaitUntilAsync(() => File.Exists(childFile) && new FileInfo(childFile).Length > 0);
            child = Process.GetProcessById(int.Parse((await File.ReadAllTextAsync(childFile)).Trim()));
            await service.StopInstanceAsync(instance.Id);
            Assert.False(service.GetStatus(instance.Id).IsRunning);
            Assert.True(child.HasExited);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            if (!unrelated.HasExited) { unrelated.Kill(entireProcessTree: true); await unrelated.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task ExternalReadinessUsesPrefixAndConfiguredKey()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var instance = new LlmInstance(Guid.NewGuid(), "External", LlmProvider.OpenAiCompatible,
            $"http://127.0.0.1:{port}/prefix/v1", "test-only-key");
        using var service = Service(new(instance));
        var serving = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal("GET /prefix/v1/models HTTP/1.1", await reader.ReadLineAsync());
            var headers = new List<string>();
            while (await reader.ReadLineAsync() is { Length: > 0 } line) headers.Add(line);
            Assert.Contains("Authorization: Bearer test-only-key", headers);
            var body = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"model\"}]}");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(body);
        });
        Assert.True((await service.ObserveAsync(instance)).IsReady);
        await serving;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrataHealthRequiresLoadedModelEvenWhenHttpIsSuccessful(bool loaded)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var instance = new LlmInstance(Guid.NewGuid(), "External Strata", LlmProvider.Strata,
            $"http://127.0.0.1:{port}/prefix/v1");
        using var service = Service(new(instance));
        var serving = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal("GET /prefix/health HTTP/1.1", await reader.ReadLineAsync());
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            var body = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"loaded\":" +
                (loaded ? "true" : "false") + "}");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(body);
        });
        Assert.Equal(loaded, (await service.ObserveAsync(instance)).IsReady);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private ManagedLlmService Service(Store store, Func<ProcessStartInfo, Process?>? launch = null) =>
        new(store, NullLogger<ManagedLlmService>.Instance, launch);

    private LlmInstance Instance()
    {
        var settings = Settings();
        return new(Guid.NewGuid(), "Managed test", LlmProvider.LlamaCpp,
            $"http://127.0.0.1:{settings.Port}/v1", Launch: settings);
    }

    private LlmLaunchSettings Settings() => new(NativeExecutable(), _root, FreePort(), ModelFile());

    private string ModelFile()
    {
        var path = Path.Combine(_root, "model with spaces.gguf");
        if (!File.Exists(path)) File.WriteAllText(path, "fixture only");
        return path;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string NativeExecutable() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") : "/bin/sleep";

    private static Process Sleeper() => Process.Start(new ProcessStartInfo(NativeExecutable(),
        OperatingSystem.IsWindows() ? "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 90\"" : "90")
        { UseShellExecute = false, CreateNoWindow = true })!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class Store(params LlmInstance[] instances) : ILlmConfigurationStore
    {
        public LlmConfiguration Configuration { get; set; } = new(instances, []);
        public int Updates { get; private set; }
        public Task<LlmConfiguration> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Configuration);
        public Task UpdateAsync(Func<LlmConfiguration, LlmConfiguration> update, CancellationToken cancellationToken = default)
        {
            Configuration = update(Configuration);
            Updates++;
            return Task.CompletedTask;
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
