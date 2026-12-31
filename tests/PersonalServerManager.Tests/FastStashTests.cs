using System.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalServerManager.Hydrus;
using PersonalServerManager.Management;
using PersonalServerManager.Stash;
using PersonalServerManager.Tools;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class FastStashTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("psm-faststash-").FullName;
    private readonly JsonFastStashInstanceStore _store;
    private readonly JsonStashInstanceStore _stashStore;

    public FastStashTests()
    {
        File.WriteAllText(Path.Combine(_folder, FastStashInstance.ExecutableName), string.Empty);
        _store = new(Path.Combine(_folder, "faststash-instances.json"));
        _stashStore = new(Path.Combine(_folder, "stash.json"), new EphemeralDataProtectionProvider().CreateProtector("test"));
    }

    [Fact]
    public async Task StoreRoundTripsInstancesAndRejectsInvalidOnes()
    {
        var managed = CreateManaged("Zeta") with { StashInstanceId = Guid.NewGuid(), StartWithApp = true };
        var external = new FastStashInstance(Guid.NewGuid(), "Alpha", new Uri("http://tools.example:5765"));
        await _store.SaveAsync(managed);
        await _store.SaveAsync(external);

        var loaded = await _store.GetAllAsync();
        Assert.Equal(["Alpha", "Zeta"], loaded.Select(item => item.Name));
        Assert.Equal(managed, loaded[1]);
        Assert.Equal("http://tools.example:5765/", loaded[0].BrowserUrl);
        Assert.Equal($"/managed/faststash/{managed.Id:D}/", loaded[1].BrowserUrl);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(CreateManaged("Same folder") with { InstallationFolder = _folder + "\\" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(CreateManaged("No exe") with { InstallationFolder = Path.Combine(_folder, "empty") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(managed with { BaseUrl = new Uri("http://192.168.1.2:5765/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.SaveAsync(external with { BaseUrl = new Uri("http://user@tools.example/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.UpdateAsync(external with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task CorruptConfigurationIsLeftUntouched()
    {
        var path = Path.Combine(_folder, "faststash-instances.json");
        await File.WriteAllTextAsync(path, "not json");
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.GetAllAsync());
        Assert.Equal("not json", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaunchBindsLoopbackAndPassesTheLinkedStash(bool managedStash)
    {
        var stash = managedStash
            ? new StashInstance(Guid.NewGuid(), "Main", new Uri("http://127.0.0.1:9999/graphql"), new Uri("http://127.0.0.1:9999/"), null, _folder)
            : new StashInstance(Guid.NewGuid(), "Main", new Uri("https://stash.example/graphql"), new Uri("https://stash.example/"), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "stash-win.exe"), string.Empty);
        await _stashStore.SaveAsync(stash);
        var instance = CreateManaged("Captions") with { StashInstanceId = stash.Id };
        await _store.SaveAsync(instance);

        var launched = await StartAsync(instance.Id);

        Assert.NotNull(launched);
        Assert.Equal(Path.Combine(_folder, FastStashInstance.ExecutableName), launched.FileName);
        Assert.Equal(_folder, launched.WorkingDirectory);
        Assert.Equal(["--urls", $"http://127.0.0.1:{instance.Port}"], launched.ArgumentList);
        Assert.Equal(instance.PathBase, launched.Environment["PSM_PATH_BASE"]);
        Assert.Equal(stash.WebUiUrl.AbsoluteUri, launched.Environment["PSM_STASH_URL"]);
        Assert.Equal(managedStash ? $"/managed/stash/{stash.Id:D}/" : "https://stash.example/", launched.Environment["PSM_STASH_BROWSER_URL"]);
    }

    [Fact]
    public async Task LaunchWithoutALinkKeepsTheSavedStashUrl()
    {
        var instance = CreateManaged("Captions");
        await _store.SaveAsync(instance);
        var launched = await StartAsync(instance.Id);
        Assert.NotNull(launched);
        Assert.False(launched.Environment.ContainsKey("PSM_STASH_URL"));
    }

    [Fact]
    public async Task LaunchFailsWhenTheLinkedStashWasRemoved()
    {
        var instance = CreateManaged("Captions") with { StashInstanceId = Guid.NewGuid() };
        await _store.SaveAsync(instance);
        using var service = CreateService(_ => throw new InvalidOperationException("must not launch"));
        await service.StartInstanceAsync(instance.Id);
        Assert.Contains("linked Stash instance no longer exists", service.GetStatus(instance.Id).Message);
    }

    private async Task<ProcessStartInfo?> StartAsync(Guid id)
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
            await service.RemoveInstanceAsync("FastStash", id);
        }
        Assert.Empty(await _store.GetAllAsync());
        return launched;
    }

    private ManagedBackendService CreateService(Func<ProcessStartInfo, Process?> launch) => new(_stashStore,
        new JsonHydrusInstanceStore(Path.Combine(_folder, "hydrus.json"), new EphemeralDataProtectionProvider().CreateProtector("test")),
        NullLogger<ManagedBackendService>.Instance, launchProcess: launch, fastStashStore: _store);

    private FastStashInstance CreateManaged(string name)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new(Guid.NewGuid(), name, new Uri($"http://127.0.0.1:{port}/"), _folder, port);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
