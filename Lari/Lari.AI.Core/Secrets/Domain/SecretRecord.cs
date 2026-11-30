namespace Lari.AI.Core.Secrets.Domain;

/// <summary>
/// A stored secret. The value is kept encrypted.
/// </summary>
/// <param name="TenantId">The tenant that owns the secret.</param>
/// <param name="Key">Name of the secret.</param>
/// <param name="EncryptedValue">The encrypted value.</param>
/// <param name="Iv">The initialization vector used to encrypt it.</param>
/// <param name="CreatedAt">When the secret was created.</param>
/// <param name="UpdatedAt">When the secret was last changed.</param>
public sealed record SecretRecord(
    string TenantId,
    string Key,
    string EncryptedValue,
    string Iv,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
