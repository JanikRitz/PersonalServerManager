using System.Security.Cryptography;
using System.Text;

namespace PersonalServerManager.Security;

/// <summary>Signed "remember me" tokens for the permanent login link. The token is an
/// HMAC over a fixed purpose string with a per-install secret, so it can live in a
/// bookmark and be replayed from browsers whose cookie jar is per-session (the Hermes
/// Android app's built-in browser asks for the password on every open otherwise)
/// without ever carrying the password itself.</summary>
public sealed class AutoLoginTokens
{
    private const string Purpose = "autologin.v1";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _filePath;

    public AutoLoginTokens(string dataDirectory)
    {
        _filePath = Path.Combine(dataDirectory, "auto-login.key");
    }

    /// <summary>Appends a diagnostic line to logs\autologin.log next to the key file, so
    /// magic-link requests stay inspectable even when PSM runs in a hidden console.</summary>
    public void AppendDiagnostic(string line)
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath)!;
            var logPath = Path.Combine(directory, "logs", "autologin.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, line + Environment.NewLine);
        }
        catch (IOException)
        {
            // Diagnostics must never break sign-in.
        }
    }

    public async Task<string> MakeTokenAsync(CancellationToken cancellationToken = default)
    {
        var secret = await GetOrCreateSecretAsync(cancellationToken);
        return Convert.ToBase64String(Sign(secret));
    }

    public async Task<bool> VerifyAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var secret = await GetOrCreateSecretAsync(cancellationToken);
        var expected = Sign(secret);
        var provided = TryDecode(token);
        return provided is not null && CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    private static byte[] Sign(string secret) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(Purpose));

    private static byte[]? TryDecode(string token)
    {
        try
        {
            return Convert.FromBase64String(token);
        }
        catch (FormatException)
        {
            // Some clients percent-encode the query before handing it to the
            // WebView; undo that before giving up.
        }

        try
        {
            return Convert.FromBase64String(Uri.UnescapeDataString(token));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<string> GetOrCreateSecretAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(_filePath))
            {
                return await File.ReadAllTextAsync(_filePath, cancellationToken);
            }

            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            await File.WriteAllTextAsync(_filePath, secret, cancellationToken);
            return secret;
        }
        finally
        {
            _gate.Release();
        }
    }
}