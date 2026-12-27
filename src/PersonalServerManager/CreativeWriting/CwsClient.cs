using System.Net.Http.Json;

namespace PersonalServerManager.CreativeWriting;

public sealed record CwsSnippet(int Id, string Source, string Author, string Text, IReadOnlyList<string> Tags, DateTimeOffset AddedDate);

public interface ICwsClient
{
    Task<IReadOnlyList<CwsSnippet>> GetSnippetsAsync(CwsInstance instance, string query, CancellationToken cancellationToken = default);
}

public sealed class CwsClient(HttpClient client) : ICwsClient
{
    public async Task<IReadOnlyList<CwsSnippet>> GetSnippetsAsync(CwsInstance instance, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(query);
        var uri = new Uri(instance.ApiBaseUrl, "api/snippets?query=" + Uri.EscapeDataString(query));
        return await client.GetFromJsonAsync<CwsSnippet[]>(uri, cancellationToken)
            ?? throw new InvalidDataException("Creative Writing Snippets returned an invalid snippet list.");
    }
}
