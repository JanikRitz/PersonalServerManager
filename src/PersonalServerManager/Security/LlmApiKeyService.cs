using System.Security.Cryptography;
using System.Text;
using PersonalServerManager.Llm;

namespace PersonalServerManager.Security;

public sealed class LlmApiKeyService(ILlmConfigurationStore store)
{
    public async Task<string> GenerateAndStoreAsync(CancellationToken cancellationToken = default)
    {
        var key = "psm_llm_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await store.UpdateAsync(config => config with { ApiKeyHash = hash }, cancellationToken);
        return key;
    }

    public Task RevokeAsync(CancellationToken cancellationToken = default) =>
        store.UpdateAsync(config => config with { ApiKeyHash = null }, cancellationToken);

    public static bool Verify(string key, string? hash)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 1024 || hash is not { Length: 64 }) return false;
        if (!hash.All(Uri.IsHexDigit)) return false;
        var expected = Convert.FromHexString(hash);
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
