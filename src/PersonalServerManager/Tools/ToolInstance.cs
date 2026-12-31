using System.Text.Json.Serialization;

namespace PersonalServerManager.Tools;

public enum ToolKind { FastStash, OcrEditor }

public sealed record ToolDefinition(ToolKind Kind, string Name, string Route, string ExecutableName, int DefaultPort,
    string Icon, string ExampleFolder)
{
    public static IReadOnlyList<ToolDefinition> All { get; } =
    [
        new(ToolKind.FastStash, "FastStash", "faststash", "FastStash_MudBlazor.exe", 5765, "/icons/faststash.ico", @"M:\Tools\FastStash"),
        new(ToolKind.OcrEditor, "OCR Editor", "ocreditor", "OCR_Editor_Standalone.exe", 5045, "/icons/ocreditor.svg", @"M:\Tools\OCR_Editor")
    ];

    public static ToolDefinition For(ToolKind kind) => All.Single(item => item.Kind == kind);
}

public sealed record ToolInstance(Guid Id, ToolKind Kind, string Name, Uri BaseUrl, string? InstallationFolder = null,
    int Port = 0, bool StartWithApp = false)
{
    public string? Icon { get; init; }

    // The connections below only apply to managed FastStash instances.
    public Guid? StashInstanceId { get; init; }
    public bool AutomaticOcrEditor { get; init; } = true;
    public Guid? OcrEditorId { get; init; }
    public string? LlmAlias { get; init; }

    [JsonIgnore] public ToolDefinition Definition => ToolDefinition.For(Kind);
    [JsonIgnore] public bool IsManaged => !string.IsNullOrWhiteSpace(InstallationFolder);
    [JsonIgnore] public string PathBase => $"/managed/{Definition.Route}/{Id:D}";
    [JsonIgnore] public string BrowserUrl => IsManaged ? PathBase + "/" : BaseUrl.AbsoluteUri;

    public ToolInstance? FindOcrEditor(IEnumerable<ToolInstance> tools)
    {
        var editors = tools.Where(item => item.Kind == ToolKind.OcrEditor);
        return AutomaticOcrEditor
            ? editors.OrderByDescending(item => item.IsManaged).FirstOrDefault()
            : editors.FirstOrDefault(item => item.Id == OcrEditorId);
    }
}

public interface IToolInstanceStore
{
    Task<IReadOnlyList<ToolInstance>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ToolInstance instance, CancellationToken cancellationToken = default);
    Task UpdateAsync(ToolInstance instance, CancellationToken cancellationToken = default);
    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);
}
