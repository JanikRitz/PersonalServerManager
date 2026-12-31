using System.Text.Json;
using PersonalServerManager.Management;

namespace PersonalServerManager.Tools;

public sealed class JsonFastStashInstanceStore(string filePath) : IFastStashInstanceStore
{
    private const string InvalidFileMessage = "The FastStash configuration file is invalid. It was left untouched.";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<FastStashInstance>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            return stored.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally { _gate.Release(); }
    }

    public Task SaveAsync(FastStashInstance instance, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(instance, false, cancellationToken);

    public Task UpdateAsync(FastStashInstance instance, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(instance, true, cancellationToken);

    private async Task SaveCoreAsync(FastStashInstance instance, bool requireExisting, CancellationToken cancellationToken)
    {
        var normalized = Normalize(instance);
        ManagedBackendService.ValidateFastStashInstance(normalized);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            var existing = stored.FindIndex(item => item.Id == normalized.Id);
            if (requireExisting && existing < 0)
                throw new InvalidDataException("The FastStash instance no longer exists.");
            // FastStash keeps its settings in the installation folder, and starting an instance stops any process from it.
            if (normalized.IsManaged && stored.Any(item => item.Id != normalized.Id && item.IsManaged &&
                string.Equals(FolderKey(item), FolderKey(normalized), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Another managed FastStash instance already uses this installation folder.");
            if (existing < 0) stored.Add(normalized);
            else stored[existing] = normalized;
            await WriteAsync(stored, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await ReadAsync(cancellationToken);
            if (stored.RemoveAll(item => item.Id == id) > 0)
                await WriteAsync(stored, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private static string FolderKey(FastStashInstance instance) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(instance.InstallationFolder!));

    private static FastStashInstance Normalize(FastStashInstance instance)
    {
        if (string.IsNullOrWhiteSpace(instance.Name) || instance.Name.Trim().Length > 60)
            throw new InvalidDataException("Enter a FastStash instance name of up to 60 characters.");
        var url = instance.BaseUrl;
        if (url is null || !url.IsAbsoluteUri || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidDataException("The FastStash URL must be an HTTP(S) URL without credentials, query, or fragment.");

        return instance with
        {
            Name = instance.Name.Trim(),
            BaseUrl = new Uri(url.AbsoluteUri.TrimEnd('/') + "/"),
            InstallationFolder = instance.IsManaged ? instance.InstallationFolder!.Trim() : null,
            StartWithApp = instance.IsManaged && instance.StartWithApp,
            StashInstanceId = instance.IsManaged ? instance.StashInstanceId : null
        };
    }

    private async Task<List<FastStashInstance>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath)) return [];
        try
        {
            await using var stream = File.OpenRead(filePath);
            var stored = await JsonSerializer.DeserializeAsync<List<FastStashInstance>>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException(InvalidFileMessage);
            // Managed folder checks run on save and start so a moved installation does not hide every instance.
            for (var index = 0; index < stored.Count; index++)
                stored[index] = Normalize(stored[index] ?? throw new InvalidDataException(InvalidFileMessage));
            if (stored.Select(item => item.Id).Distinct().Count() != stored.Count)
                throw new InvalidDataException(InvalidFileMessage);
            return stored;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or InvalidDataException)
        {
            throw new InvalidDataException(InvalidFileMessage);
        }
    }

    private async Task WriteAsync(List<FastStashInstance> stored, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, stored, JsonOptions, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}
