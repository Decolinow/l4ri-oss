using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Secrets.Ports;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// Encrypts the provider data of a job handle with the host's secret encryption service before it reaches the job ledger, and
/// reads it back. The data may hold signed URLs, so it is never stored or logged in plain text.
/// </summary>
public sealed class GenerationJobProviderDataProtector(ISecretEncryptionService encryption)
{
    /// <summary>Encrypts the data; <see langword="null"/> when there is none.</summary>
    public (string CipherText, string Iv)? Protect(IReadOnlyDictionary<string, string>? providerData)
    {
        if (providerData is not { Count: > 0 })
        {
            return null;
        }

        var (cipher, iv) = encryption.Encrypt(JsonSerializer.Serialize(providerData));
        return (cipher, iv);
    }

    /// <summary>The data of a job, or <see langword="null"/> when it has none, it was dropped, or it cannot be decrypted.</summary>
    public IReadOnlyDictionary<string, string>? Unprotect(GenerationJobRecord job)
    {
        if (job.ProtectedProviderData is null || job.ProviderDataIv is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(encryption.Decrypt(job.ProtectedProviderData, job.ProviderDataIv));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
