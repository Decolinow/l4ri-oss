using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Secrets.Infrastructure;

/// <summary>
/// Encrypts secrets with AES. The key comes from <c>LARI_ENCRYPTION_KEY</c>; <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c> (comma separated)
/// lists keys that are no longer used to encrypt but still decrypt, so the key can be rotated without stopping the service: put the new
/// key in <c>LARI_ENCRYPTION_KEY</c> and the old one in the previous list. A value written by <see cref="Encrypt"/> names the key that
/// encrypted it (<c>v3:{keyId}:{nonce}</c>), so <see cref="Decrypt"/> goes straight to that key and a retired key fails with a message
/// that names the missing id; a value written before key ids existed is tried against the current key and then each previous one.
/// </summary>
public sealed class AesEncryptionService : IKeyAwareSecretEncryption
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

    /// <summary>Prefix of a value written before key ids existed, encrypted with the current key of that time.</summary>
    public const string VersionTwoPrefix = "v2:";

    /// <summary>Prefix of the nonce written by <see cref="Encrypt"/>: <c>v3:{keyId}:{nonce}</c>.</summary>
    public const string VersionThreePrefix = "v3:";

    /// <summary>Configuration name of the comma separated keys that still decrypt but no longer encrypt.</summary>
    public const string PreviousKeysSetting = "LARI_ENCRYPTION_PREVIOUS_KEYS";

    private static readonly byte[] VersionTwoInfo = "lari-secret-v2"u8.ToArray();

    // The key that encrypts, then the retired keys in the order they were configured.
    private readonly KeyMaterial _current;
    private readonly IReadOnlyList<KeyMaterial> _all;

    private sealed record KeyMaterial(string Id, byte[] LegacyKey, byte[] KeyV2);

    /// <summary>
    /// Creates the service. Throws <see cref="InvalidOperationException"/> when <c>LARI_ENCRYPTION_KEY</c> is missing, or it or a previous key is too short, a placeholder or repeated.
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

        _current = Validate(keyString, "LARI_ENCRYPTION_KEY");
        var all = new List<KeyMaterial> { _current };
        foreach (var entry in ReadPreviousKeys(configuration))
        {
            var key = Validate(entry, PreviousKeysSetting);
            if (all.Any(existing => existing.Id == key.Id))
            {
                throw new InvalidOperationException(
                    $"{PreviousKeysSetting} repeats a key (id {key.Id}) that is already configured.");
            }

            all.Add(key);
        }

        _all = all;
    }

    /// <summary>
    /// The raw retired keys of <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c> (comma separated, blanks dropped), in the order configured. Anything
    /// that derives a key from the host secret (the data-protection key ring, the access cache MAC) reads the same list, so a rotation
    /// that moves the current key to this list keeps everything that was written under it readable.
    /// </summary>
    public static IReadOnlyList<string> ReadPreviousKeys(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var previous = configuration[PreviousKeysSetting];
        return string.IsNullOrWhiteSpace(previous)
            ? []
            : previous.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static KeyMaterial Validate(string keyString, string setting)
    {
        if (keyString.Length < MinimumKeyLength)
        {
            throw new InvalidOperationException(
                $"{setting} is too short ({keyString.Length} characters). It must be " +
                $"at least {MinimumKeyLength} characters to provide adequate entropy.");
        }

        if (KnownInsecureKeys.Contains(keyString, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"{setting} is set to a well-known placeholder value that must never " +
                "be used outside local development. Generate a unique random key.");
        }

        var bytes = Encoding.UTF8.GetBytes(keyString);
        // Ensure 32 bytes (256 bits)
        var legacy = SHA256.HashData(bytes);
        var keyV2 = HKDF.DeriveKey(HashAlgorithmName.SHA256, bytes, 32, salt: null, info: VersionTwoInfo);
        // The id is a short hash of a separate derivation, so it says nothing usable about the key itself.
        var id = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes("lari-key-id:" + keyString))[..4]).ToLowerInvariant();
        return new KeyMaterial(id, legacy, keyV2);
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

    // Refuses bytes that are not UTF-8: how a wrong key is noticed on a value that carries no authentication tag.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <inheritdoc />
    public string CurrentKeyId => _current.Id;

    /// <inheritdoc />
    public string? KeyIdOf(string iv)
    {
        ArgumentNullException.ThrowIfNull(iv);
        if (!iv.StartsWith(VersionThreePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = iv[VersionThreePrefix.Length..];
        var separator = rest.IndexOf(':', StringComparison.Ordinal);
        return separator > 0 ? rest[..separator] : null;
    }

    /// <inheritdoc />
    public (string EncryptedValue, string Iv) Encrypt(string plainText)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSizeBytes];

        using (var aesGcm = new AesGcm(_current.KeyV2, TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
        }

        // Tag is prepended so Decrypt can split it back out without a separate field —
        // the interface only carries EncryptedValue/Iv, not a third slot for the tag.
        var combined = new byte[TagSizeBytes + cipherBytes.Length];
        tag.CopyTo(combined, 0);
        cipherBytes.CopyTo(combined, TagSizeBytes);

        return (Convert.ToBase64String(combined), $"{VersionThreePrefix}{_current.Id}:{Convert.ToBase64String(nonce)}");
    }

    /// <inheritdoc />
    public string Decrypt(string encryptedValue, string iv)
    {
        if (iv.StartsWith(VersionThreePrefix, StringComparison.Ordinal))
        {
            var rest = iv[VersionThreePrefix.Length..];
            var separator = rest.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                throw new CryptographicException("A versioned value does not name its key.");
            }

            var keyId = rest[..separator];
            var key = _all.FirstOrDefault(candidate => candidate.Id == keyId)
                ?? throw new CryptographicException(
                    $"The value was encrypted with key id {keyId}, which is not configured. " +
                    $"Add that key to {PreviousKeysSetting} to read it.");
            return DecryptGcm(encryptedValue, ReadNonce(rest[(separator + 1)..]), key.KeyV2);
        }

        if (iv.StartsWith(VersionTwoPrefix, StringComparison.Ordinal))
        {
            var nonce = ReadNonce(iv[VersionTwoPrefix.Length..]);
            return TryEachKey(key => DecryptGcm(encryptedValue, nonce, key.KeyV2));
        }

        var ivBytes = Convert.FromBase64String(iv);

        return ivBytes.Length switch
        {
            NonceSizeBytes => TryEachKey(key => DecryptGcm(encryptedValue, ivBytes, key.LegacyKey)),
            LegacyCbcIvSizeBytes => TryEachKey(key => DecryptLegacyCbc(encryptedValue, ivBytes, key.LegacyKey)),
            _ => throw new CryptographicException(
                $"Unrecognized IV/nonce length ({ivBytes.Length} bytes) — expected " +
                $"{NonceSizeBytes} (AES-GCM) or {LegacyCbcIvSizeBytes} (legacy AES-CBC)."),
        };
    }

    private static byte[] ReadNonce(string base64)
    {
        var nonce = Convert.FromBase64String(base64);
        if (nonce.Length != NonceSizeBytes)
        {
            throw new CryptographicException(
                $"Unrecognized nonce length ({nonce.Length} bytes) for a versioned value — expected {NonceSizeBytes}.");
        }

        return nonce;
    }

    /// <summary>
    /// Reads a value that does not name its key: the current key first, then each previous one, so a value written before key
    /// ids existed survives a rotation. When no key opens it, the failure of the current key is thrown.
    /// </summary>
    private string TryEachKey(Func<KeyMaterial, string> decrypt)
    {
        CryptographicException? first = null;
        foreach (var key in _all)
        {
            try
            {
                return decrypt(key);
            }
            catch (CryptographicException exception)
            {
                first ??= exception;
            }
            catch (FormatException exception)
            {
                first ??= new CryptographicException(exception.Message, exception);
            }
        }

        throw first!;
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
    /// MFA data stay readable. A wrong key passes the padding check about once in 256 times, so the result must also be valid UTF-8
    /// (everything that was ever encrypted is); that makes a wrong key all but certain to fail, but it is not authentication:
    /// re-encrypt old values (<c>api/admin</c> secret re-encryption) to retire this path. Every value passed back through <see cref="Encrypt"/> (e.g. on the
    /// next update) is re-written with the versioned key, so this path is exercised less over time without
    /// needing a dedicated migration sweep.
    /// </summary>
    private static string DecryptLegacyCbc(string encryptedValue, byte[] ivBytes, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = ivBytes;

        using var decryptor = aes.CreateDecryptor(aes.Key, aes.IV);
        using var ms = new MemoryStream(Convert.FromBase64String(encryptedValue));
        using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
        using var plain = new MemoryStream();
        cs.CopyTo(plain);

        try
        {
            return StrictUtf8.GetString(plain.ToArray()).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException exception)
        {
            throw new CryptographicException("The value could not be decrypted with this key.", exception);
        }
    }
}
