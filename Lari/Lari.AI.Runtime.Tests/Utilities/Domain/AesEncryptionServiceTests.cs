using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class AesEncryptionServiceTests
{
    private const string ValidKey = "unit-test-encryption-key-with-enough-entropy";

    private const string OtherKey = "a-different-key-with-more-than-thirty-two-chars";

    private static AesEncryptionService CreateService(string? key = ValidKey, string? previousKeys = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["LARI_ENCRYPTION_KEY"] = key,
            ["LARI_ENCRYPTION_PREVIOUS_KEYS"] = previousKeys
        };
        return new AesEncryptionService(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Fact]
    public void KeyIdOf_NamesTheKeyThatWroteAValue_AndNothingForAValueThatDoesNotName_One()
    {
        var old = CreateService(OtherKey);
        var rotated = CreateService(ValidKey, OtherKey);

        var (_, iv) = old.Encrypt("secret");

        Assert.Equal(old.CurrentKeyId, rotated.KeyIdOf(iv));
        Assert.NotEqual(rotated.CurrentKeyId, rotated.KeyIdOf(iv));
        Assert.Equal(rotated.CurrentKeyId, rotated.KeyIdOf(rotated.Encrypt("secret").Iv));
        Assert.Null(rotated.KeyIdOf("v2:AAAAAAAAAAAAAAAA"));
        Assert.Null(rotated.KeyIdOf(Convert.ToBase64String(new byte[12])));
        Assert.Null(rotated.KeyIdOf("v3:nokeyseparator"));
    }

    [Fact]
    public void ReadPreviousKeys_SplitsTrimsAndDropsBlanks()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("LARI_ENCRYPTION_PREVIOUS_KEYS", " a , ,b,")]).Build();

        Assert.Equal(["a", "b"], AesEncryptionService.ReadPreviousKeys(configuration));
        Assert.Empty(AesEncryptionService.ReadPreviousKeys(new ConfigurationBuilder().Build()));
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

        Assert.Equal(12, Convert.FromBase64String(iv[(iv.LastIndexOf(':') + 1)..]).Length);
    }

    [Fact]
    public void Encrypt_WritesAVersionedNonce()
    {
        var (_, iv) = CreateService().Encrypt("value");

        Assert.StartsWith("v3:", iv);
        Assert.DoesNotContain('.', iv);
    }

    [Fact]
    public void Decrypt_ReadsAValueItWrote()
    {
        var service = CreateService();
        var (encryptedValue, iv) = service.Encrypt("version-two-secret");

        Assert.Equal("version-two-secret", service.Decrypt(encryptedValue, iv));
    }

    [Fact]
    public void Decrypt_ReadsAValueOnlyWithTheSameKey()
    {
        var (encryptedValue, iv) = CreateService().Encrypt("version-two-secret");

        Assert.ThrowsAny<CryptographicException>(
            () => CreateService(OtherKey).Decrypt(encryptedValue, iv));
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

        var nonceStart = iv.LastIndexOf(':') + 1;
        var tamperedIvBytes = Convert.FromBase64String(iv[nonceStart..]);
        tamperedIvBytes[0] ^= 0xFF;
        var tamperedIv = iv[..nonceStart] + Convert.ToBase64String(tamperedIvBytes);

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
    public void Encrypt_NamesTheKeyAndTheNameDoesNotChangeForTheSameKey()
    {
        var (_, first) = CreateService().Encrypt("value");
        var (_, second) = CreateService().Encrypt("value");
        var (_, other) = CreateService(OtherKey).Encrypt("value");

        var keyId = first.Split(':')[1];
        Assert.Equal(8, keyId.Length);
        Assert.Equal(keyId, second.Split(':')[1]);
        Assert.NotEqual(keyId, other.Split(':')[1]);
        Assert.DoesNotContain(ValidKey, first);
    }

    [Fact]
    public void AfterARotation_ThePreviousKeyStillReadsOldValuesAndTheNewKeyWritesNewOnes()
    {
        var (oldValue, oldIv) = CreateService(ValidKey).Encrypt("written-before-rotation");

        var rotated = CreateService(OtherKey, previousKeys: ValidKey);
        var (newValue, newIv) = rotated.Encrypt("written-after-rotation");

        Assert.Equal("written-before-rotation", rotated.Decrypt(oldValue, oldIv));
        Assert.Equal("written-after-rotation", rotated.Decrypt(newValue, newIv));
        Assert.NotEqual(oldIv.Split(':')[1], newIv.Split(':')[1]);
        // The new key alone cannot read what the retired key wrote, and the message names the key to add back.
        var error = Assert.Throws<CryptographicException>(() => CreateService(OtherKey).Decrypt(oldValue, oldIv));
        Assert.Contains(oldIv.Split(':')[1], error.Message);
        Assert.Contains("LARI_ENCRYPTION_PREVIOUS_KEYS", error.Message);
    }

    [Fact]
    public void AValueWithoutAKeyId_IsReadByTheCurrentKeyThenEachPreviousKey()
    {
        // Written by the service before key ids existed ("v2:" nonce, HKDF key) and before versioning (SHA-256 key), under the old key.
        var (versionTwoValue, versionTwoIv) = EncryptWithVersionTwo(ValidKey, "version-two-secret");
        var (legacyCbcValue, legacyCbcIv) = EncryptWithLegacyAesCbc(ValidKey, "pre-migration-secret");
        var rotated = CreateService(OtherKey, previousKeys: ValidKey);

        Assert.Equal("version-two-secret", rotated.Decrypt(versionTwoValue, versionTwoIv));
        Assert.Equal("pre-migration-secret", rotated.Decrypt(legacyCbcValue, legacyCbcIv));
        Assert.Equal(
            "written-before-versioning",
            rotated.Decrypt("NLLxHZiUCUgT8mj5B2yJ9hJkGU/KCbmKRwTvmvvy2BQTe4LOU59WAXM=", "JlFaBIxnazPS2sll"));
        Assert.ThrowsAny<CryptographicException>(() => CreateService(OtherKey).Decrypt(versionTwoValue, versionTwoIv));
    }

    [Fact]
    public void Decrypt_AValueWithoutAuthentication_NeverReturnsTextReadWithTheWrongKey()
    {
        // AES-CBC has no tag: find a value whose padding the wrong key accepts, which is what made decryption flaky.
        var wrongKey = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(OtherKey));
        string encryptedValue, iv;
        var attempts = 0;
        do
        {
            (encryptedValue, iv) = EncryptWithLegacyAesCbc(ValidKey, "pre-migration-secret");
            Assert.True(++attempts < 100_000);
        }
        while (!PaddingAccepted(wrongKey, encryptedValue, iv));

        Assert.ThrowsAny<CryptographicException>(() => CreateService(OtherKey).Decrypt(encryptedValue, iv));
        Assert.Equal("pre-migration-secret", CreateService(OtherKey, previousKeys: ValidKey).Decrypt(encryptedValue, iv));
    }

    private static bool PaddingAccepted(byte[] key, string encryptedValue, string iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        try
        {
            aes.DecryptCbc(Convert.FromBase64String(encryptedValue), Convert.FromBase64String(iv));
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    [Fact]
    public void Constructor_WithAPreviousKeyThatIsShortAPlaceholderOrRepeated_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => CreateService(previousKeys: "short"));
        Assert.Throws<InvalidOperationException>(
            () => CreateService(previousKeys: "LARI_DEVELOPMENT_KEY_DO_NOT_USE_IN_PROD_123456"));
        Assert.Throws<InvalidOperationException>(() => CreateService(previousKeys: ValidKey));
        Assert.Throws<InvalidOperationException>(() => CreateService(previousKeys: $"{OtherKey}, {OtherKey}"));
        Assert.NotNull(CreateService(previousKeys: $" {OtherKey} , another-previous-key-with-more-than-32-chars "));
    }

    [Fact]
    public void Decrypt_WithAnUnrecognizedIvLength_Throws()
    {
        var service = CreateService();
        var badIv = Convert.ToBase64String(new byte[8]);

        Assert.Throws<CryptographicException>(() => service.Decrypt("irrelevant", badIv));
    }

    /// <summary>The value the service wrote while the nonce carried only the "v2:" prefix and no key id.</summary>
    private static (string EncryptedValue, string Iv) EncryptWithVersionTwo(string keyString, string plainText)
    {
        var key = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, System.Text.Encoding.UTF8.GetBytes(keyString), 32, salt: null, info: "lari-secret-v2"u8.ToArray());
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = System.Text.Encoding.UTF8.GetBytes(plainText);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(nonce, plain, cipher, tag);
        }

        return (Convert.ToBase64String([.. tag, .. cipher]), "v2:" + Convert.ToBase64String(nonce));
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
