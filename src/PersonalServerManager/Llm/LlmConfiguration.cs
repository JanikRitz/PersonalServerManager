using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using PersonalServerManager.Covers;

namespace PersonalServerManager.Llm;

public enum LlmProvider { OpenAiCompatible, LlamaCpp, Strata }

public sealed record LlmLaunchSettings(
    string ExecutablePath = "", string WorkingDirectory = "", int Port = 8080,
    string ModelPath = "", string ModelId = "local-model", int ContextSize = 32768,
    string CacheType = "f16", string GpuLayers = "all", int Parallel = 1,
    string ProjectorPath = "", string StrataScriptPath = "", string StrataConfigPath = "",
    string? LegacyArguments = null, bool StartWithApp = false, string StrataComponentsDirectory = "");

public sealed record LlmInstance(Guid Id, string Name, LlmProvider Provider, string BaseUrl,
    string? ApiKey = null, LlmLaunchSettings? Launch = null, string? GpuGroup = "gpu-0")
{
    public bool IsManaged => Launch is not null;
}

public sealed record LlmModelAlias(string Name, Guid InstanceId, string Model,
    bool DiscoverModel = false);

public sealed record LlmConfiguration(
    IReadOnlyList<LlmInstance> Instances,
    IReadOnlyList<LlmModelAlias> Aliases,
    string? CoverAlias = null,
    string? ApiKeyHash = null,
    bool LegacyMigrationComplete = true)
{
    public static LlmConfiguration Empty => new([], []);
}

public interface ILlmConfigurationStore
{
    Task<LlmConfiguration> GetAsync(CancellationToken cancellationToken = default);
    Task UpdateAsync(Func<LlmConfiguration, LlmConfiguration> update, CancellationToken cancellationToken = default);
}

public sealed class JsonLlmConfigurationStore(string filePath, IDataProtector protector,
    string? legacyDirectory = null) : ILlmConfigurationStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private const int MaximumFileBytes = 4 * 1024 * 1024;

    public async Task<LlmConfiguration> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await ReadAsync(cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task UpdateAsync(Func<LlmConfiguration, LlmConfiguration> update, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await WriteAsync(Validate(update(await ReadAsync(cancellationToken))), cancellationToken); }
        finally { _gate.Release(); }
    }

    private async Task<LlmConfiguration> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
        {
            var imported = await ImportLegacyAsync(cancellationToken);
            await WriteAsync(imported, cancellationToken);
            return imported;
        }
        try
        {
            await using var stream = File.OpenRead(filePath);
            if (stream.Length > MaximumFileBytes) throw new InvalidDataException();
            var config = await JsonSerializer.DeserializeAsync<LlmConfiguration>(stream, Options, cancellationToken)
                ?? throw new InvalidDataException();
            if (config.Instances is null || config.Instances.Any(instance => instance is null))
                throw new InvalidDataException();
            config = config with
            {
                Instances = config.Instances.Select(instance => instance with
                {
                    ApiKey = instance.ApiKey is null ? null : protector.Unprotect(instance.ApiKey)
                }).ToArray()
            };
            return Validate(config);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException
            or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidDataException("The LLM configuration is invalid or could not be decrypted. It was left untouched.", exception);
        }
    }

    private async Task<LlmConfiguration> ImportLegacyAsync(CancellationToken cancellationToken)
    {
        if (legacyDirectory is null) return LlmConfiguration.Empty;
        var promptPath = Path.Combine(legacyDirectory, "cover-prompt-settings.json");
        var processPath = Path.Combine(legacyDirectory, "managed-prompt-server.json");
        if (!File.Exists(promptPath) && !File.Exists(processPath)) return LlmConfiguration.Empty;
        try
        {
            var prompt = await new CoverPromptService(promptPath).GetSettingsAsync(cancellationToken);
            ManagedPromptServerSettings? process = null;
            if (File.Exists(processPath))
            {
                await using var stream = File.OpenRead(processPath);
                if (stream.Length > 64 * 1024) throw new InvalidDataException();
                process = await JsonSerializer.DeserializeAsync<ManagedPromptServerSettings>(stream, Options, cancellationToken)
                    ?? throw new InvalidDataException();
                if (process.ExecutablePath is null || process.Arguments is null || process.WorkingDirectory is null)
                    throw new InvalidDataException();
            }
            var id = Guid.NewGuid();
            var launch = string.IsNullOrWhiteSpace(process?.ExecutablePath) ? null : new LlmLaunchSettings(
                ExecutablePath: process.ExecutablePath, WorkingDirectory: process.WorkingDirectory,
                Port: new Uri(prompt.BaseUrl).Port, LegacyArguments: process.Arguments, StartWithApp: process.StartWithApp);
            return Validate(new LlmConfiguration(
                [new(id, "Imported cover LLM", LlmProvider.OpenAiCompatible, prompt.BaseUrl, Launch: launch)],
                [new("cover-default", id, prompt.Model, string.IsNullOrWhiteSpace(prompt.Model))], "cover-default"));
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException("LLM migration failed. Check the original cover prompt and managed prompt-server settings; they were left untouched.", exception);
        }
    }

    public static LlmConfiguration Validate(LlmConfiguration config)
    {
        if (config.Instances is null || config.Aliases is null || !config.LegacyMigrationComplete ||
            config.Instances.Count > 100 || config.Aliases.Count > 1000)
            throw new InvalidDataException("The LLM inventory is invalid.");
        if (config.Instances.Any(item => item is null) || config.Aliases.Any(item => item is null) ||
            config.Instances.Select(item => item.Id).Distinct().Count() != config.Instances.Count ||
            config.Aliases.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != config.Aliases.Count)
            throw new InvalidDataException("LLM instance IDs and public model aliases must be unique.");
        foreach (var item in config.Instances)
        {
            if (item.Id == Guid.Empty || !ValidText(item.Name, 60) || !Enum.IsDefined(item.Provider) ||
                !Uri.TryCreate(item.BaseUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                item.BaseUrl.Length > 2048 || item.BaseUrl.Any(char.IsControl) ||
                item.ApiKey is { Length: > 8192 } || item.ApiKey?.Any(char.IsControl) == true ||
                item.GpuGroup is not null && !ValidText(item.GpuGroup, 100))
                throw new InvalidDataException("Enter a valid LLM name, HTTP(S) inference base URL, key, and GPU group.");
            if (item.Launch is not { } launch) continue;
            if (launch.ExecutablePath is null || launch.ExecutablePath.Length > 4096 ||
                !Path.IsPathFullyQualified(launch.ExecutablePath) || launch.ExecutablePath.Any(char.IsControl) ||
                launch.WorkingDirectory is null || launch.WorkingDirectory.Any(char.IsControl) ||
                launch.WorkingDirectory.Length > 4096 ||
                launch.WorkingDirectory.Length > 0 && !Path.IsPathFullyQualified(launch.WorkingDirectory) ||
                launch.ModelPath is null || launch.ModelId is null || launch.CacheType is null || launch.GpuLayers is null ||
                launch.ProjectorPath is null || launch.StrataScriptPath is null || launch.StrataConfigPath is null ||
                launch.StrataComponentsDirectory is null ||
                launch.StrataComponentsDirectory.Length > 0 && !Path.IsPathFullyQualified(launch.StrataComponentsDirectory) ||
                launch.Port is < 1 or > 65535 ||
                launch.LegacyArguments is { Length: > 16384 } || launch.LegacyArguments?.Contains('\0') == true)
                throw new InvalidDataException("Managed LLMs require absolute native executable/working paths and a valid port.");
            if (launch.LegacyArguments is null && uri != new Uri($"http://127.0.0.1:{launch.Port}/v1"))
                throw new InvalidDataException("Managed LLM inference must use http://127.0.0.1:{port}/v1.");
        }
        foreach (var alias in config.Aliases)
        {
            if (!ValidText(alias.Name, 128) || alias.Name.Any(char.IsWhiteSpace) ||
                !config.Instances.Any(item => item.Id == alias.InstanceId) ||
                alias.Model is null || alias.Model.Length > 1024 || alias.Model.Any(char.IsControl) ||
                !alias.DiscoverModel && string.IsNullOrWhiteSpace(alias.Model))
                throw new InvalidDataException("Each alias needs a name, existing instance, and upstream model ID.");
        }
        if (config.ApiKeyHash is not null && (config.ApiKeyHash.Length != 64 || !config.ApiKeyHash.All(Uri.IsHexDigit)))
            throw new InvalidDataException("The inference key digest is invalid.");
        return config;
    }

    private static bool ValidText(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);

    private async Task WriteAsync(LlmConfiguration config, CancellationToken cancellationToken)
    {
        Validate(config);
        var stored = config with
        {
            Instances = config.Instances.Select(instance => instance with
            {
                ApiKey = instance.ApiKey is null ? null : protector.Protect(instance.ApiKey)
            }).ToArray()
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Options);
        if (bytes.Length > MaximumFileBytes) throw new InvalidDataException("The LLM configuration is too large.");
        var path = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
