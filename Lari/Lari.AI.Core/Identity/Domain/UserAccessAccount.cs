using Lari.AI.Core.Secrets.Domain;

namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The stored account of a user: the profile plus the secrets used to sign in.
/// </summary>
/// <param name="Profile">The user as the API shows them.</param>
/// <param name="PasswordHash">Hash of the password.</param>
/// <param name="PasswordSalt">Salt used for the password hash.</param>
/// <param name="PasswordIterations">Iteration count used for the password hash.</param>
public sealed record UserAccessAccount(
    UserAccessProfile Profile,
    string PasswordHash,
    string PasswordSalt,
    int PasswordIterations)
{
    /// <summary>Identities at external providers linked to the account. Empty by default.</summary>
    public IReadOnlyList<ExternalLogin> ExternalLogins { get; init; } = [];

    /// <summary>
    /// The encrypted authenticator secret; <c>null</c> when multi-factor authentication is not set up.
    /// </summary>
    public EncryptedValue? MfaSecret { get; init; }

    /// <summary>
    /// The encrypted secret of an enrollment that has started and not yet been confirmed; <c>null</c> otherwise.
    /// </summary>
    public EncryptedValue? PendingMfaSecret { get; init; }

    /// <summary>Whether multi-factor authentication is enabled for the account.</summary>
    public bool MfaEnabled { get; init; }

    /// <summary>Hashes of the unused recovery codes. Empty by default.</summary>
    public IReadOnlyList<string> MfaRecoveryCodeHashes { get; init; } = [];
}
