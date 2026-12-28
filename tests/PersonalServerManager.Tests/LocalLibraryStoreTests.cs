using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalServerManager.LocalLibraries;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class LocalLibraryStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("psm-local-store-").FullName;

    [Fact]
    public async Task LegacyJsonPreservesIdsKindsAndDefaultsWithoutEnablingAutostart()
    {
        var path = Path.Combine(_root, "instances.json");
        var id = Guid.NewGuid();
        var legacy = System.Text.Json.JsonSerializer.Serialize(new[] { new { id, name = "Legacy", rootPath = _root, kind = 2 } });
        await File.WriteAllTextAsync(path, legacy);
        var instance = Assert.Single(await new JsonLocalLibraryStore(path).GetAllAsync());
        Assert.Equal(id, instance.Id);
        Assert.Equal(LocalLibraryKind.CalibreComic, instance.Kind);
        Assert.True(instance.IsManaged);
        Assert.Equal(8080, instance.ManagedPort);
        Assert.False(instance.StartWithApp);
        Assert.False(instance.AutoGitPull);
        Assert.Null(instance.CalibreInstallationFolder);
        Assert.Equal(legacy, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ExternalAndPerLibrarySettingsRoundTripWithoutFolderAccess()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        var external = new LocalLibraryInstance(Guid.NewGuid(), "Remote", "", LocalLibraryKind.Calibre,
            new Uri("https://calibre.example/base/"), "Library ID");
        var managed = new LocalLibraryInstance(Guid.NewGuid(), "Managed", _root, LocalLibraryKind.Calibre,
            ManagedPort: 9090, StartWithApp: true, CalibreInstallationFolder: _root);
        var notes = new LocalLibraryInstance(Guid.NewGuid(), "Notes", _root, LocalLibraryKind.Notes, AutoGitPull: true,
            HydrusInstanceId: Guid.NewGuid(), StashInstanceId: Guid.NewGuid());
        await store.SaveAsync(external);
        await store.SaveAsync(managed);
        await store.SaveAsync(notes);
        Assert.Contains(external, await store.GetAllAsync());
        Assert.Contains(managed, await store.GetAllAsync());
        Assert.Contains(notes, await store.GetAllAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(external with { AutoGitPull = true }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(managed with { StashInstanceId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(notes with { HydrusInstanceId = Guid.Empty }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(managed with { ManagedPort = 80 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(external with { ContentServerUrl = null, ContentServerLibraryId = null }));
    }

    [Fact]
    public async Task ManagedCalibrePersistsSettingsAndDoesNotTakeOverAnOccupiedPort()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        var settingsPath = Path.Combine(_root, "calibre-server.json");
        using var server = new ManagedCalibreServer(settingsPath, store, NullLogger<ManagedCalibreServer>.Instance);
        Assert.Equal(new ManagedCalibreSettings(), await server.GetSettingsAsync());
        await server.StartServerAsync();
        Assert.Contains("Add a Calibre library", server.GetStatus().Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.SaveSettingsAsync(new(65536, true)));

        var library = new LocalLibraryInstance(Guid.NewGuid(), "Comics", _root, LocalLibraryKind.CalibreComic);
        await store.SaveAsync(library);
        await File.WriteAllTextAsync(Path.Combine(_root, "metadata.db"), string.Empty);
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        try
        {
            var settings = new ManagedCalibreSettings(((IPEndPoint)listener.LocalEndpoint).Port, true);
            await server.SaveSettingsAsync(settings);
            using var restored = new ManagedCalibreServer(settingsPath, store, NullLogger<ManagedCalibreServer>.Instance);
            Assert.Equal(settings, await restored.GetSettingsAsync());
            await restored.StartServerAsync();
            Assert.Null(restored.GetStatus().Url);
            Assert.Contains("already in use", restored.GetStatus().Message);
            Assert.Equal(library, restored.WithReaderConnection(library));
            await restored.StopServerAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, settings.Port);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task PersistsCalibreReaderConfigurationAndBuildsNativeLinks()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        var instance = new LocalLibraryInstance(Guid.NewGuid(), "Comics", _root, LocalLibraryKind.CalibreComic,
            new Uri("https://calibre.example/reader"), "Books & Comics");
        await store.SaveAsync(instance);
        var restored = Assert.Single(await store.GetAllAsync());
        Assert.Equal(instance, restored);
        Assert.Equal("https://calibre.example/reader/#mode=read_book&library_id=Books%20%26%20Comics&book_id=42&fmt=cbz",
            restored.GetCalibreReaderUrl("42", "CBZ")?.AbsoluteUri);
        Assert.Equal("https://calibre.example/reader/get/pdf/42/Books%20%26%20Comics?content_disposition=inline",
            restored.GetCalibreReaderUrl("42", "PDF")?.AbsoluteUri);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(instance with { ContentServerLibraryId = null }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(instance with { Kind = LocalLibraryKind.Notes }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(instance with { ContentServerUrl = new Uri("https://secret@calibre.example/") }));
    }

    [Fact]
    public async Task PerLibraryIconsRoundTripWithSparseEntriesAndNullCollections()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        var configured = new LocalLibraryInstance(Guid.NewGuid(), "Configured", _root, LocalLibraryKind.Calibre)
        {
            AdditionalRootPaths = [Path.Combine(_root, "First"), Path.Combine(_root, "Second"), Path.Combine(_root, "Third")],
            LibraryIcons = ["/icons/first.svg", null, "/icons/third.svg"]
        };
        var defaults = new LocalLibraryInstance(Guid.NewGuid(), "Defaults", _root, LocalLibraryKind.Calibre);

        await store.SaveAsync(configured);
        await store.SaveAsync(defaults);

        var restored = await store.GetAllAsync();
        var restoredConfigured = Assert.Single(restored, instance => instance.Id == configured.Id);
        Assert.Equal(new string?[] { "/icons/first.svg", null, "/icons/third.svg" }, restoredConfigured.LibraryIcons);
        Assert.Equal("/icons/first.svg", restoredConfigured.LibraryIcon(0));
        Assert.Null(restoredConfigured.LibraryIcon(1));
        Assert.Equal("/icons/third.svg", restoredConfigured.LibraryIcon(2));
        Assert.Null(restoredConfigured.LibraryIcon(3));
        Assert.Null(restoredConfigured.LibraryIcon(-1));
        Assert.Null(Assert.Single(restored, instance => instance.Id == defaults.Id).LibraryIcons);
    }

    [Fact]
    public void LibraryUploadKeysAreStableAndDistinct()
    {
        var id = Guid.NewGuid();
        var key = LocalLibraryInstance.LibraryUploadKey(id, 0);
        Assert.Equal(key, LocalLibraryInstance.LibraryUploadKey(id, 0));
        Assert.NotEqual(key, LocalLibraryInstance.LibraryUploadKey(id, 1));
        Assert.NotEqual(key, LocalLibraryInstance.LibraryUploadKey(Guid.NewGuid(), 0));
    }

    [Theory]
    [InlineData(false, "https://calibre.example:8081/base/#library_id=Books%20%26%20Comics&panel=book_list")]
    [InlineData(true, "/base/#library_id=Books%20%26%20Comics&panel=book_list")]
    public void BookListHrefEscapesLibraryIdsForExternalAndManagedServers(bool isManaged, string expected)
    {
        var href = LocalLibraryInstance.GetBookListHref(
            new Uri("https://calibre.example:8081/base/"), "Books & Comics", isManaged);

        Assert.Equal(expected, href);
    }

    [Theory]
    [InlineData(null, false, "https://calibre.example:8081/base/")]
    [InlineData("", false, "https://calibre.example:8081/base/")]
    [InlineData(null, true, "/base/")]
    [InlineData("", true, "/base/")]
    public void BookListHrefOmitsMissingLibraryId(string? libraryId, bool isManaged, string expected)
    {
        var href = LocalLibraryInstance.GetBookListHref(
            new Uri("https://calibre.example:8081/base/"), libraryId, isManaged);

        Assert.Equal(expected, href);
    }

    [Fact]
    public async Task SavesUpdatesAndRemovesWithConcurrentSaves()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        Assert.Empty(await store.GetAllAsync());
        var instances = Enumerable.Range(0, 10).Select(index =>
            new LocalLibraryInstance(Guid.NewGuid(), $"Library {index}", _root, LocalLibraryKind.Notes)).ToArray();
        await Task.WhenAll(instances.Select(instance => store.SaveAsync(instance)));
        Assert.Equal(10, (await store.GetAllAsync()).Count);
        await store.SaveAsync(instances[0] with { Name = "Updated" });
        Assert.Contains(await store.GetAllAsync(), instance => instance.Name == "Updated");
        await store.RemoveAsync(instances[0].Id);
        Assert.Equal(9, (await store.GetAllAsync()).Count);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[{\"id\":\"b5f6e5f1-b07c-49cc-a9a2-236713903511\",\"name\":\"Fixture\",\"rootPath\":\"relative\",\"kind\":0}]")]
    public async Task InvalidConfigurationIsPreserved(string invalid)
    {
        var path = Path.Combine(_root, "instances.json");
        await File.WriteAllTextAsync(path, invalid);
        var store = new JsonLocalLibraryStore(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAllAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(
            new LocalLibraryInstance(Guid.NewGuid(), "Notes", _root, LocalLibraryKind.Notes)));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RemoveAsync(Guid.NewGuid()));
        Assert.Equal(invalid, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("C:relative")]
    [InlineData("\\relative")]
    [InlineData("C:\\bad\u0001path")]
    [InlineData("C:\\bad*path")]
    [InlineData("C:\\NUL")]
    [InlineData("C:\\AUX.txt")]
    [InlineData("C:\\COM1")]
    [InlineData("C:\\relative\\..\\escape")]
    public async Task RejectsUnsafeRoot(string root)
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(
            new LocalLibraryInstance(Guid.NewGuid(), "Notes", root, LocalLibraryKind.Notes)));
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        var store = new JsonLocalLibraryStore(Path.Combine(_root, "instances.json"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetAllAsync(cancellation.Token));
    }

    public void Dispose() => Directory.Delete(_root, true);
}