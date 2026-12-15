using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using PersonalServerManager.Covers;
using PersonalServerManager.Llm;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class LlmConfigurationTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("psm-llm-config-").FullName;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private JsonLlmConfigurationStore Store => new(Path.Combine(_directory, "llm.json"),
        new EphemeralDataProtectionProvider().CreateProtector("test"), _directory);

    [Fact]
    public async Task MigrationPreservesLegacySettingsAndDoesNotRunTwice()
    {
        var executable = Path.Combine(_directory, "legacy.exe");
        var promptPath = Path.Combine(_directory, "cover-prompt-settings.json");
        var processPath = Path.Combine(_directory, "managed-prompt-server.json");
        var promptJson = JsonSerializer.Serialize(new CoverPromptSettings("http://127.0.0.1:8123/prefix/v1", "", "Keep this."), Options);
        var processJson = JsonSerializer.Serialize(new ManagedPromptServerSettings(executable, "--model \"existing.gguf\"", _directory, true), Options);
        await File.WriteAllTextAsync(promptPath, promptJson);
        await File.WriteAllTextAsync(processPath, processJson);
        var store = Store;
        var config = await store.GetAsync();
        var instance = Assert.Single(config.Instances);
        Assert.Equal("http://127.0.0.1:8123/prefix/v1", instance.BaseUrl);
        Assert.Equal(executable, instance.Launch!.ExecutablePath);
        Assert.Equal("--model \"existing.gguf\"", instance.Launch.LegacyArguments);
        Assert.True(instance.Launch.StartWithApp);
        Assert.True(Assert.Single(config.Aliases).DiscoverModel);
        Assert.Equal("cover-default", config.CoverAlias);
        Assert.Equal(instance.Id, Assert.Single((await store.GetAsync()).Instances).Id);
        Assert.Equal(promptJson, await File.ReadAllTextAsync(promptPath));
        Assert.Equal(processJson, await File.ReadAllTextAsync(processPath));
    }

    [Fact]
    public async Task CleanInstallationHasNoPhantomInstanceAndInvalidLegacyFileRemainsUntouched()
    {
        Assert.Empty((await Store.GetAsync()).Instances);
        File.Delete(Path.Combine(_directory, "llm.json"));
        var legacy = Path.Combine(_directory, "cover-prompt-settings.json");
        await File.WriteAllTextAsync(legacy, "{broken");
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.GetAsync());
        Assert.Equal("{broken", await File.ReadAllTextAsync(legacy));
        Assert.False(File.Exists(Path.Combine(_directory, "llm.json")));
    }

    [Fact]
    public async Task KeysAreEncryptedAndDuplicateAliasesDoNotOverwriteConfiguration()
    {
        var store = Store;
        var id = Guid.NewGuid();
        await store.UpdateAsync(config => config with
        {
            Instances = [new(id, "Endpoint", LlmProvider.OpenAiCompatible, "http://localhost:9000/v1", "fixture-upstream-key")],
            Aliases = [new("public-model", id, "upstream-model")]
        });
        var file = Path.Combine(_directory, "llm.json");
        var before = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("fixture-upstream-key", before);
        Assert.Equal("fixture-upstream-key", Assert.Single((await store.GetAsync()).Instances).ApiKey);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.UpdateAsync(config => config with
        {
            Aliases = [new("same", id, "one"), new("same", id, "two")]
        }));
        Assert.Equal(before, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ProcessOnlySettingsAreImportedWithLegacyDefaults()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "managed-prompt-server.json"),
            JsonSerializer.Serialize(new ManagedPromptServerSettings(Path.Combine(_directory, "server.exe"), "--serve"), Options));
        var config = await Store.GetAsync();
        Assert.NotNull(Assert.Single(config.Instances).Launch);
        Assert.Equal("http://127.0.0.1:8080/v1", config.Instances[0].BaseUrl);
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
