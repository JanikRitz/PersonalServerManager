namespace PersonalServerManager.CreativeWriting;

/// <summary>
/// A Creative Writing Snippets instance. The app binds its own fixed ports
/// (5163 web UI, 5288 MCP HTTP), so PSM never reconfigures its URLs for a
/// managed instance; they are stored so clients and MCP configs can point
/// at the running process.
/// </summary>
public sealed record CwsInstance(Guid Id, string Name, Uri WebUiUrl, Uri McpUrl, bool IsManaged,
    string? InstallationFolder = null, bool StartWithApp = false)
{
    public const int DefaultWebUiPort = 5163;
    public const int DefaultMcpPort = 5288;
    public const string ExecutableName = "CreativeWritingSnippets_MudBlazor.exe";

    public static Uri DefaultWebUiUrl { get; } = new($"http://127.0.0.1:{DefaultWebUiPort}/");
    public static Uri DefaultMcpUrl { get; } = new($"http://127.0.0.1:{DefaultMcpPort}/");

    public string? Icon { get; init; }

    public string PathBase => $"/managed/cws/{Id:D}";
    public Uri ApiBaseUrl => IsManaged ? new Uri($"http://127.0.0.1:{WebUiUrl.Port}{PathBase}/") : WebUiUrl;
    public string BrowserUrl => IsManaged ? PathBase + "/" : WebUiUrl.AbsoluteUri;
}

public interface ICwsInstanceStore
{
    Task<IReadOnlyList<CwsInstance>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(CwsInstance instance, CancellationToken cancellationToken = default);
    Task UpdateAsync(CwsInstance instance, CancellationToken cancellationToken = default);
    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);
}
