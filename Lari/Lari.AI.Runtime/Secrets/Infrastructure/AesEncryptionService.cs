using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Secrets.Infrastructure;

/// <summary>Encrypts secrets with AES. The key comes from <c>LARI_ENCRYPTION_KEY</c>.</summary>
public sealed class AesEncryptionService : ISecretEncryptionService
{
    /// <summary>
    /// Minimum accepted length for the raw <c>LARI_ENCRYPTION_KEY</c> value. This is a floor on
    /// operator error (a short, guessable string), not a substitute for real key generation
    /// guidance — the key is hashed with SHA-256 regardless of input length, so this does not
    /// change the derived key size.
    /// </summary>
    public const int MinimumKeyLength = 32;

    private static readonly string[] KnownInsecureKeys =
    [
        "LARI_DEVELOPMENT_KEY_DO_NOT_USE_IN_PROD_123456",
    ];

    /// <summary>Prefix of the nonce written by <see cref="Encrypt"/>; marks a value encrypted with the versioned key.</summary>
    public const string VersionTwoPrefix = "v2:";

    private static readonly byte[] VersionTwoInfo = "lari-secret-v2"u8.ToArray();

    // Key that values written before versioning were encrypted with (one SHA-256 of the configured string).
    private readonly byte[] _key;

    // Key for values written with the "v2:" nonce prefix, derived with HKDF so it can be told apart from _key.
    private readonly byte[] _keyV2;

    /// <summary>
    /// Creates the service. Throws <see cref="InvalidOperationException"/> when <c>LARI_ENCRYPTION_KEY</c> is missing or too short.
    /// </summary>
    public AesEncryptionService(IConfiguration configuration)
    {
        var keyString = configuration["LARI_ENCRYPTION_KEY"];

        if (string.IsNullOrWhiteSpace(keyString))
        {
            throw new InvalidOperationException(
                "LARI_ENCRYPTION_KEY is not configured. This key encrypts all tenant secrets " +
                "and MFA credentials at rest and must be set explicitly (e.g. a random string " +
                $"of at least {MinimumKeyLength} characters) before the application can start. " +
                "There is no safe default.");
        }

        if (keyString.Length < MinimumKeyLength)
        {
            throw new InvalidOperationException(
                $"LARI_ENCRYPTION_KEY is too short ({keyString.Length} characters). It must be " +
                $"at least {MinimumKeyLength} characters to provide adequate entropy.");
        }

        if (KnownInsecureKeys.Contains(keyString, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "LARI_ENCRYPTION_KEY is set to a well-known placeholder value that must never " +
                "be used outside local development. Generate a unique random key.");
        }

        // Ensure 32 bytes (256 bits)
        using var sha256 = SHA256.Create();
        _key = sha256.ComputeHash(Encoding.UTF8.GetBytes(keyString));
        _keyV2 = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(keyString), 32, salt: null, info: VersionTwoInfo);
    }

    /// <summary>
    /// AES-GCM nonce size in bytes (NIST-recommended for GCM). Distinct from
    /// <see cref="LegacyCbcIvSizeBytes"/>, which lets <see cref="Decrypt"/> tell apart
    /// pre-migration (AES-CBC) and current (AES-GCM) values without a separate version field.
    /// </summary>
    private const int NonceSizeBytes = 12;

    private const int TagSizeBytes = 16;

    /// <summary>AES-CBC IV size written by every value encrypted before the move to AES-GCM.</summary>
    private const int LegacyCbcIvSizeBytes = 16;

    /// <inheritdoc />
    public (string EncryptedValue, string Iv) Encrypt(string plainText)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSizeBytes];

        using (var aesGcm = new AesGcm(_keyV2, TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
        }

        // Tag is prepended so Decrypt can split it back out without a separate field —
        // the interface only carries EncryptedValue/Iv, not a third slot for the tag.
        var combined = new byte[TagSizeBytes + cipherBytes.Length];
        tag.CopyTo(combined, 0);
        cipherBytes.CopyTo(combined, TagSizeBytes);

        return (Convert.ToBase64String(combined), VersionTwoPrefix + Convert.ToBase64String(nonce));
    }

    /// <inheritdoc />
    public string Decrypt(string encryptedValue, string iv)
    {
        if (iv.StartsWith(VersionTwoPrefix, StringComparison.Ordinal))
        {
            var nonce = Convert.FromBase64String(iv[VersionTwoPrefix.Length..]);
            if (nonce.Length != NonceSizeBytes)
            {
                throw new CryptographicException(
                    $"Unrecognized nonce length ({nonce.Length} bytes) for a versioned value — expected {NonceSizeBytes}.");
            }

            return DecryptGcm(encryptedValue, nonce, _keyV2);
        }

        var ivBytes = Convert.FromBase64String(iv);

        return ivBytes.Length switch
        {
            NonceSizeBytes => DecryptGcm(encryptedValue, ivBytes, _key),
            LegacyCbcIvSizeBytes => DecryptLegacyCbc(encryptedValue, ivBytes),
            _ => throw new CryptographicException(
                $"Unrecognized IV/nonce length ({ivBytes.Length} bytes) — expected " +
                $"{NonceSizeBytes} (AES-GCM) or {LegacyCbcIvSizeBytes} (legacy AES-CBC)."),
        };
    }

    private static string DecryptGcm(string encryptedValue, byte[] nonce, byte[] key)
    {
        var combined = Convert.FromBase64String(encryptedValue);
        if (combined.Length < TagSizeBytes)
        {
            throw new CryptographicException("Encrypted value is too short to contain an authentication tag.");
        }

        var tag = combined[..TagSizeBytes];
        var cipherBytes = combined[TagSizeBytes..];
        var plainBytes = new byte[cipherBytes.Length];

        using var aesGcm = new AesGcm(key, TagSizeBytes);
        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }

    /// <summary>
    /// Reads values written before the move to AES-GCM. AES-CBC has no authentication
    /// tag, so this path offers no tamper detection — it exists only so pre-existing secrets and
    /// MFA data stay readable. Every value passed back through <see cref="Encrypt"/> (e.g. on the
    /// next update) is re-written with the versioned key, so this path is exercised less over time without
    /// needing a dedicated migration sweep.
    /// </summary>
    private string DecryptLegacyCbc(string encryptedValue, byte[] ivBytes)
    {
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = ivBytes;

        using var decryptor = aes.CreateDecryptor(aes.Key, aes.IV);
        using var ms = new MemoryStream(Convert.FromBase64String(encryptedValue));
        using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
        using var sr = new StreamReader(cs);

        return sr.ReadToEnd();
    }
}
