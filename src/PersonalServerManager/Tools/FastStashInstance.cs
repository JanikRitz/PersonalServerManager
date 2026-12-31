namespace PersonalServerManager.Tools;

public sealed record FastStashInstance(Guid Id, string Name, Uri BaseUrl, string? InstallationFolder = null,
    int Port = FastStashInstance.DefaultPort, bool StartWithApp = false, Guid? StashInstanceId = null)
{
    public const int DefaultPort = 5765;
    public const string ExecutableName = "FastStash_MudBlazor.exe";

    public string? Icon { get; init; }

    public bool IsManaged => !string.IsNullOrWhiteSpace(InstallationFolder);
    public string PathBase => $"/managed/faststash/{Id:D}";
    public string BrowserUrl => IsManaged ? PathBase + "/" : BaseUrl.AbsoluteUri;
}

public interface IFastStashInstanceStore
{
    Task<IReadOnlyList<FastStashInstance>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(FastStashInstance instance, CancellationToken cancellationToken = default);
    Task UpdateAsync(FastStashInstance instance, CancellationToken cancellationToken = default);
    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);
}
