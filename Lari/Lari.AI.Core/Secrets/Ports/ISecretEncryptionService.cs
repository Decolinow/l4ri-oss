namespace Lari.AI.Core.Secrets.Ports;

/// <summary>Encrypts and decrypts secret values.</summary>
public interface ISecretEncryptionService
{
    /// <summary>Encrypts the text and returns the ciphertext with the initialization vector.</summary>
    (string EncryptedValue, string Iv) Encrypt(string plainText);
    /// <summary>Decrypts a value produced by <see cref="Encrypt"/>.</summary>
    string Decrypt(string encryptedValue, string iv);
}
