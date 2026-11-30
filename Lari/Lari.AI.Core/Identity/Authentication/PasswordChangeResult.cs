namespace Lari.AI.Core.Identity.Authentication;

/// <summary>Why a password change was not applied.</summary>
public enum PasswordChangeFailure
{
    /// <summary>The current password is wrong, or the account is temporarily locked after repeated wrong attempts.</summary>
    InvalidCurrentPassword,

    /// <summary>The new password does not meet the policy.</summary>
    PolicyViolation,

    /// <summary>The account has no local password (it signs in through an external provider only).</summary>
    NoLocalPassword
}

/// <summary>
/// The outcome of a password change: either the new session of the caller (every other session of the user in the tenant
/// is revoked) or the reason it was refused. It never carries a password.
/// </summary>
public sealed record PasswordChangeResult(
    AuthenticationResult? Session,
    PasswordChangeFailure? Failure,
    string? Message = null)
{
    /// <summary>True when the change produced a new session.</summary>
    public bool Succeeded => Session is not null;
}
