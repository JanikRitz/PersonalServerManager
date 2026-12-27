using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalServerManager.CreativeWriting;
using PersonalServerManager.Hydrus;
using PersonalServerManager.Management;
using PersonalServerManager.Stash;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class CwsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("psm-cws-").FullName;

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void BrowserAndApiUrlsUseManagedProxyOrExternalUrl()
    {
        var instance = CreateManagedInstance("Managed");
        Assert.Equal($"/managed/cws/{instance.Id:D}/", instance.BrowserUrl);
        Assert.Equal($"http://127.0.0.1:{instance.WebUiUrl.Port}{instance.BrowserUrl}", instance.ApiBaseUrl.AbsoluteUri);
        var external = CreateExternalInstance("External");
        Assert.Equal(external.WebUiUrl.AbsoluteUri, external.BrowserUrl);
        Assert.Equal(external.WebUiUrl, external.ApiBaseUrl);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientRequestsSnippetsAndDeserializesResponse(bool managed)
    {
        var instance = managed ? CreateManagedInstance("Managed") : CreateExternalInstance("External") with { WebUiUrl = new Uri("https://example.test/base/") };
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var snippets = await new CwsClient(http).GetSnippetsAsync(instance, "a & b/?");
        Assert.Equal(new Uri(instance.ApiBaseUrl, "api/snippets?query=a%20%26%20b%2F%3F").AbsoluteUri, handler.RequestUri!.AbsoluteUri);
        var snippet = Assert.Single(snippets);
        Assert.Equal(42, snippet.Id);
        Assert.Equal("Book", snippet.Source);
        Assert.Equal("Writer", snippet.Author);
        Assert.Equal("Text", snippet.Text);
        Assert.Equal(["Fantasy", "Magic"], snippet.Tags);
        Assert.Equal(DateTimeOffset.Parse("2025-01-02T03:04:05Z"), snippet.AddedDate);
    }

    [Fact]
    public async Task StoreRoundTripsInstancesAndOrdersByName()
    {
        var store = new JsonCwsInstanceStore(Path.Combine(_folder, "cws-instances.json"));
        await File.WriteAllTextAsync(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);
        var managed = CreateManagedInstance("Zeta");
        var external = CreateExternalInstance("Alpha");
        await store.SaveAsync(managed);
        await store.SaveAsync(external);

        var loaded = await store.GetAllAsync();
        Assert.Equal(["Alpha", "Zeta"], loaded.Select(item => item.Name));
        Assert.Equal(managed.Id, loaded[1].Id);
        Assert.True(loaded[1].IsManaged);
        Assert.False(loaded[0].IsManaged);

        await store.UpdateAsync(managed with { Name = "Renamed" });
        Assert.Equal("Renamed", Assert.Single(await store.GetAllAsync(), item => item.Id == managed.Id).Name);

        await store.RemoveAsync(external.Id);
        await store.RemoveAsync(Guid.NewGuid());
        Assert.Equal(managed.Id, Assert.Single(await store.GetAllAsync()).Id);
    }

    [Fact]
    public async Task StoreRejectsInvalidInstancesAndLeavesCorruptFileUntouched()
    {
        var path = Path.Combine(_folder, "cws-instances.json");
        var store = new JsonCwsInstanceStore(path);
        await File.WriteAllTextAsync(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(CreateManagedInstance("Missing exe") with { InstallationFolder = Path.Combine(_folder, "empty") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(CreateExternalInstance("Bad URL") with { WebUiUrl = new Uri("ftp://localhost:5163/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(CreateExternalInstance("Bad URL") with { McpUrl = new Uri("http://user@localhost:5288/") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.UpdateAsync(CreateExternalInstance("Ghost")));

        await File.WriteAllTextAsync(path, "not json");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAllAsync());
        Assert.Equal("not json", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void ManagedValidationRequiresBuiltExecutableAndLoopbackUrls()
    {
        var instance = CreateManagedInstance("Snippets");
        var missing = Assert.Throws<InvalidDataException>(() => ManagedBackendService.ValidateCwsInstance(instance));
        Assert.Contains(CwsInstance.ExecutableName, missing.Message);
        File.WriteAllText(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);

        ManagedBackendService.ValidateCwsInstance(instance);
        ManagedBackendService.ValidateCwsInstance(instance with { IsManaged = false });
        Assert.Throws<InvalidDataException>(() => ManagedBackendService.ValidateCwsInstance(instance with { InstallationFolder = "relative\\cws" }));
        Assert.Throws<InvalidDataException>(() => ManagedBackendService.ValidateCwsInstance(instance with { WebUiUrl = new Uri("http://192.168.1.25:5163/") }));
        Assert.Throws<InvalidDataException>(() => ManagedBackendService.ValidateCwsInstance(instance with { McpUrl = new Uri("http://example.test/") }));
    }

    [Fact]
    public async Task ManagedCwsLaunchUsesInstallationFolderWithoutArguments()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);
        var store = new JsonCwsInstanceStore(Path.Combine(_folder, "cws-instances.json"));
        var instance = CreateManagedInstance("Snippets") with
        {
            WebUiUrl = new Uri($"http://127.0.0.1:{FreePort()}/"),
            McpUrl = new Uri($"http://127.0.0.1:{FreePort()}/")
        };
        await store.SaveAsync(instance);
        ProcessStartInfo? launched = null;
        Process? process = null;
        using var service = new ManagedBackendService(CreateStashStore(), CreateHydrusStore(),
            NullLogger<ManagedBackendService>.Instance, cwsStore: store, launchProcess: info =>
            {
                launched = info;
                return process = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p fixture=")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true });
            });
        try
        {
            await service.StartInstanceAsync(instance.Id);
            Assert.NotNull(launched);
            Assert.Equal(Path.Combine(_folder, CwsInstance.ExecutableName), launched.FileName);
            Assert.Equal(_folder, launched.WorkingDirectory);
            Assert.Empty(launched.ArgumentList);
            Assert.Equal(instance.PathBase, launched.Environment["PSM_PATH_BASE"]);
            Assert.True(service.GetStatus(instance.Id).IsRunning);
        }
        finally
        {
            if (process is not null && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await service.RemoveInstanceAsync("CreativeWriting", instance.Id);
        }
    }

    [Fact]
    public async Task AutostartStartsManagedStartWithAppInstance()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);
        var store = new JsonCwsInstanceStore(Path.Combine(_folder, "cws-instances.json"));
        var instance = CreateManagedInstance("Autostart") with
        {
            WebUiUrl = new Uri($"http://127.0.0.1:{FreePort()}/"),
            McpUrl = new Uri($"http://127.0.0.1:{FreePort()}/"),
            StartWithApp = true
        };
        await store.SaveAsync(instance);
        var launches = new List<ProcessStartInfo>();
        var processes = new List<Process>();
        using var service = new ManagedBackendService(CreateStashStore(), CreateHydrusStore(),
            NullLogger<ManagedBackendService>.Instance, cwsStore: store, launchProcess: info =>
            {
                launches.Add(info);
                var process = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p fixture=")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true });
                processes.Add(process!);
                return process;
            });
        try
        {
            await service.StartAsync(CancellationToken.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!service.GetStatus(instance.Id).IsRunning)
                await Task.Delay(10, timeout.Token);
            var launched = Assert.Single(launches);
            Assert.Equal(Path.Combine(_folder, CwsInstance.ExecutableName), launched.FileName);
            Assert.Equal(_folder, launched.WorkingDirectory);
        }
        finally
        {
            foreach (var process in processes)
            {
                if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            }
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopReclaimsUnownedCwsProcess()
    {
        var executable = Path.Combine(_folder, CwsInstance.ExecutableName);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), executable);
        var stale = Process.Start(new ProcessStartInfo(executable, "/d /c set /p fixture=")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        var store = new JsonCwsInstanceStore(Path.Combine(_folder, "cws-instances.json"));
        var instance = CreateManagedInstance("Reclaim") with
        {
            WebUiUrl = new Uri($"http://127.0.0.1:{FreePort()}/"),
            McpUrl = new Uri($"http://127.0.0.1:{FreePort()}/")
        };
        await store.SaveAsync(instance);
        using var service = new ManagedBackendService(CreateStashStore(), CreateHydrusStore(),
            NullLogger<ManagedBackendService>.Instance, cwsStore: store);
        await service.StopInstanceAsync(instance.Id);
        Assert.True(stale.WaitForExit(TimeSpan.FromSeconds(15)), "Stop did not reclaim the unowned process.");
        Assert.Equal("Stopped", service.GetStatus(instance.Id).Message);
    }

    [Fact]
    public async Task RemoveRoutesToCwsBackendAndRejectsSharedIds()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, CwsInstance.ExecutableName), string.Empty);
        var stash = CreateStashStore();
        var store = new JsonCwsInstanceStore(Path.Combine(_folder, "cws-instances.json"));
        var instance = CreateManagedInstance("Removable");
        await store.SaveAsync(instance);
        using var service = new ManagedBackendService(stash, CreateHydrusStore(),
            NullLogger<ManagedBackendService>.Instance, cwsStore: store);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RemoveInstanceAsync("CreativeWriting", Guid.NewGuid()));
        await stash.SaveAsync(new StashInstance(instance.Id, "Shared", new Uri("https://example.test/graphql"), new Uri("https://example.test/"), null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RemoveInstanceAsync("CreativeWriting", instance.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RemoveInstanceAsync("Stash", instance.Id));
        await stash.RemoveAsync(instance.Id);
        await service.RemoveInstanceAsync("CreativeWriting", instance.Id);
        Assert.Empty(await store.GetAllAsync());
    }

    private CwsInstance CreateManagedInstance(string name) =>
        new(Guid.NewGuid(), name, new Uri($"http://127.0.0.1:{FreePort()}/"), new Uri($"http://127.0.0.1:{FreePort()}/"), true, _folder);

    private static CwsInstance CreateExternalInstance(string name) =>
        new(Guid.NewGuid(), name, new Uri("http://localhost:5163/"), new Uri("http://localhost:5288/"), false);

    private JsonStashInstanceStore CreateStashStore() => new(Path.Combine(_folder, "stash.json"),
        new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider().CreateProtector("test"));

    private JsonHydrusInstanceStore CreateHydrusStore() => new(Path.Combine(_folder, "hydrus.json"),
        new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider().CreateProtector("test"));

    private sealed class FixtureHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"id":42,"source":"Book","author":"Writer","text":"Text","tags":["Fantasy","Magic"],"addedDate":"2025-01-02T03:04:05Z"}]""", Encoding.UTF8, "application/json")
            });
        }
    }

    public void Dispose() => Directory.Delete(_folder, true);
}