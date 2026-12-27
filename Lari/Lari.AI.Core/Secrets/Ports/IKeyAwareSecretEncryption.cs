namespace Lari.AI.Core.Secrets.Ports;

/// <summary>
/// A secret encryption service whose values name the key that wrote them, so a rotation can tell which stored values still depend on a
/// retired key and re-encrypt them (see <c>SecretRecryptionService</c>).
/// </summary>
public interface IKeyAwareSecretEncryption : ISecretEncryptionService
{
    /// <summary>The id of the key that <see cref="ISecretEncryptionService.Encrypt"/> writes with.</summary>
    string CurrentKeyId { get; }

    /// <summary>The id of the key that wrote a value with this initialization vector; <see langword="null"/> when the value does not name its key (written before key ids existed).</summary>
    string? KeyIdOf(string iv);
}
