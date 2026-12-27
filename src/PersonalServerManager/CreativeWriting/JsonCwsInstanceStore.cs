using System.Text.Json;
using PersonalServerManager.Management;

namespace PersonalServerManager.CreativeWriting;

public sealed class JsonCwsInstanceStore(string filePath) : ICwsInstanceStore
{
    private const string InvalidFileMessage = "The Creative Writing Snippets configuration file is invalid. It was left untouched.";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<CwsInstance>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            return stored.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(CwsInstance instance, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(instance, false, cancellationToken);

    public Task UpdateAsync(CwsInstance instance, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(instance, true, cancellationToken);

    private async Task SaveCoreAsync(CwsInstance instance, bool requireExisting, CancellationToken cancellationToken)
    {
        var normalized = Normalize(instance);
        ManagedBackendService.ValidateCwsInstance(normalized);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            var existing = stored.FindIndex(item => item.Id == normalized.Id);
            if (requireExisting && existing < 0)
                throw new InvalidDataException("The Creative Writing Snippets instance no longer exists.");
            if (existing < 0)
            {
                stored.Add(normalized);
            }
            else
            {
                stored[existing] = normalized;
            }

            await WriteAsync(stored, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            if (stored.RemoveAll(item => item.Id == id) > 0)
            {
                await WriteAsync(stored, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static CwsInstance Normalize(CwsInstance instance)
    {
        if (string.IsNullOrWhiteSpace(instance.Name) || instance.Name.Trim().Length > 60)
            throw new InvalidDataException("Enter a Creative Writing Snippets instance name of up to 60 characters.");
        ValidateEndpoint(instance.WebUiUrl, "web UI");
        ValidateEndpoint(instance.McpUrl, "MCP");

        return instance with
        {
            Name = instance.Name.Trim(),
            WebUiUrl = new Uri(instance.WebUiUrl.AbsoluteUri.TrimEnd('/') + "/"),
            McpUrl = new Uri(instance.McpUrl.AbsoluteUri.TrimEnd('/') + "/"),
            InstallationFolder = string.IsNullOrWhiteSpace(instance.InstallationFolder) ? null : instance.InstallationFolder.Trim(),
            StartWithApp = instance.IsManaged && instance.StartWithApp
        };
    }

    private static void ValidateEndpoint(Uri? url, string label)
    {
        if (url is null || !url.IsAbsoluteUri || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
        {
            throw new InvalidDataException($"The Creative Writing Snippets {label} URL must be an HTTP(S) URL without credentials, query, or fragment.");
        }
    }

    private async Task<List<CwsInstance>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(filePath);
            var stored = await JsonSerializer.DeserializeAsync<List<CwsInstance>>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException(InvalidFileMessage);
            for (var index = 0; index < stored.Count; index++)
            {
                var item = stored[index];
                if (item is null || item.Name is null || item.WebUiUrl is null || item.McpUrl is null ||
                    !item.WebUiUrl.IsAbsoluteUri || !item.McpUrl.IsAbsoluteUri)
                {
                    throw new InvalidDataException(InvalidFileMessage);
                }

                // Managed folder checks run on save and start so a moved installation does not hide every instance.
                stored[index] = Normalize(item);
            }

            if (stored.Select(item => item.Id).Distinct().Count() != stored.Count)
                throw new InvalidDataException(InvalidFileMessage);
            return stored;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or InvalidDataException)
        {
            throw new InvalidDataException(InvalidFileMessage);
        }
    }

    private async Task WriteAsync(List<CwsInstance> stored, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, stored, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
