using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class AesEncryptionServiceTests
{
    private const string ValidKey = "unit-test-encryption-key-with-enough-entropy";

    private static AesEncryptionService CreateService(string? key = ValidKey)
    {
        var settings = new Dictionary<string, string?> { ["LARI_ENCRYPTION_KEY"] = key };
        return new AesEncryptionService(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Fact]
    public void Constructor_WithMissingKey_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => CreateService(key: null));
    }

    [Fact]
    public void Constructor_WithBlankKey_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => CreateService(key: "   "));
    }

    [Fact]
    public void Constructor_WithTooShortKey_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => CreateService(key: "short-key"));
    }

    [Fact]
    public void Constructor_WithKnownInsecureDefault_Throws()
    {
        Assert.Throws<InvalidOperationException>(
            () => CreateService(key: "LARI_DEVELOPMENT_KEY_DO_NOT_USE_IN_PROD_123456"));
    }

    [Fact]
    public void Constructor_WithValidKey_Succeeds()
    {
        var service = CreateService();

        Assert.NotNull(service);
    }

    [Fact]
    public void EncryptThenDecrypt_RoundTripsThePlainText()
    {
        var service = CreateService();

        var (encryptedValue, iv) = service.Encrypt("super-secret-value");
        var decrypted = service.Decrypt(encryptedValue, iv);

        Assert.Equal("super-secret-value", decrypted);
    }

    [Fact]
    public void Encrypt_UsesA12ByteNonce_NotTheLegacy16ByteCbcIv()
    {
        var service = CreateService();

        var (_, iv) = service.Encrypt("value");

        Assert.Equal(12, Convert.FromBase64String(iv["v2:".Length..]).Length);
    }

    [Fact]
    public void Encrypt_WritesAVersionedNonce()
    {
        var (_, iv) = CreateService().Encrypt("value");

        Assert.StartsWith("v2:", iv);
        Assert.DoesNotContain('.', iv);
    }

    [Fact]
    public void Decrypt_ReadsAVersionTwoValue()
    {
        var service = CreateService();
        var (encryptedValue, iv) = service.Encrypt("version-two-secret");

        Assert.Equal("version-two-secret", service.Decrypt(encryptedValue, iv));
    }

    [Fact]
    public void Decrypt_ReadsAVersionTwoValueOnlyWithTheSameKey()
    {
        var (encryptedValue, iv) = CreateService().Encrypt("version-two-secret");

        Assert.ThrowsAny<CryptographicException>(
            () => CreateService("a-different-key-with-more-than-thirty-two-chars").Decrypt(encryptedValue, iv));
    }

    [Fact]
    public void Decrypt_StillReadsAValueWrittenBeforeVersioning()
    {
        // Produced by the service before versioned nonces existed, with ValidKey (AES-GCM, SHA-256 key, 12-byte nonce).
        const string encryptedValue = "NLLxHZiUCUgT8mj5B2yJ9hJkGU/KCbmKRwTvmvvy2BQTe4LOU59WAXM=";
        const string iv = "JlFaBIxnazPS2sll";

        Assert.Equal("written-before-versioning", CreateService().Decrypt(encryptedValue, iv));
    }

    [Fact]
    public void Decrypt_WhenCiphertextIsTampered_ThrowsInsteadOfReturningCorruptedPlaintext()
    {
        var service = CreateService();
        var (encryptedValue, iv) = service.Encrypt("super-secret-value");

        var tampered = Convert.FromBase64String(encryptedValue);
        tampered[^1] ^= 0xFF;
        var tamperedValue = Convert.ToBase64String(tampered);

        Assert.ThrowsAny<CryptographicException>(() => service.Decrypt(tamperedValue, iv));
    }

    [Fact]
    public void Decrypt_WhenNonceIsTampered_ThrowsInsteadOfReturningCorruptedPlaintext()
    {
        var service = CreateService();
        var (encryptedValue, iv) = service.Encrypt("super-secret-value");

        var tamperedIvBytes = Convert.FromBase64String(iv["v2:".Length..]);
        tamperedIvBytes[0] ^= 0xFF;
        var tamperedIv = "v2:" + Convert.ToBase64String(tamperedIvBytes);

        Assert.ThrowsAny<CryptographicException>(() => service.Decrypt(encryptedValue, tamperedIv));
    }

    [Fact]
    public void Decrypt_WithALegacy16ByteCbcIv_StillDecryptsValuesWrittenBeforeTheGcmMigration()
    {
        var service = CreateService();
        var (encryptedValue, iv) = EncryptWithLegacyAesCbc(ValidKey, "pre-migration-secret");

        var decrypted = service.Decrypt(encryptedValue, iv);

        Assert.Equal("pre-migration-secret", decrypted);
    }

    [Fact]
    public void Decrypt_WithAnUnrecognizedIvLength_Throws()
    {
        var service = CreateService();
        var badIv = Convert.ToBase64String(new byte[8]);

        Assert.Throws<CryptographicException>(() => service.Decrypt("irrelevant", badIv));
    }

    /// <summary>
    /// Reproduces exactly what <c>AesEncryptionService.Encrypt</c> did before the S7.2 migration
    /// to AES-GCM, so the legacy-decrypt path can be tested against a real pre-migration value
    /// without relying on a stored fixture.
    /// </summary>
    private static (string EncryptedValue, string Iv) EncryptWithLegacyAesCbc(string keyString, string plainText)
    {
        using var sha256 = SHA256.Create();
        var key = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(keyString));

        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();

        using var encryptor = aes.CreateEncryptor(aes.Key, aes.IV);
        using var ms = new MemoryStream();
        using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
        using (var sw = new StreamWriter(cs))
        {
            sw.Write(plainText);
        }

        return (Convert.ToBase64String(ms.ToArray()), Convert.ToBase64String(aes.IV));
    }
}
