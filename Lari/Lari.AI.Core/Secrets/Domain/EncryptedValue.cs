namespace Lari.AI.Core.Secrets.Domain;

/// <summary>
/// A value encrypted by an <see cref="Ports.ISecretEncryptionService"/>.
/// </summary>
/// <param name="CipherText">The encrypted text.</param>
/// <param name="Iv">The initialization vector used.</param>
public sealed record EncryptedValue(string CipherText, string Iv);
