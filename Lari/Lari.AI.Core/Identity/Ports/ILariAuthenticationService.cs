using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// Sign-in, sessions and second factor of the host users. Methods that check credentials answer <see langword="null"/> or
/// <see langword="false"/> for any failure (unknown user, wrong password, locked account, expired token) without saying which, so a caller
/// cannot learn whether an identifier is registered. Tokens are opaque; an implementation stores only their hash.
/// </summary>
public interface ILariAuthenticationService
{
    /// <summary>Whether the tenant has at least one user; hosts use it to offer the first-user registration.</summary>
    ValueTask<bool> HasRegisteredUsersAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a local account and its tenant membership and returns the profile.</summary>
    /// <exception cref="InvalidOperationException">The email or the user name is already taken in the tenant.</exception>
    ValueTask<UserAccessProfile> RegisterAsync(
        RegisterUserCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a password sign-in by email or user name. Returns a session, or an MFA challenge when the user has a second factor (finish with
    /// <see cref="VerifyMfaChallengeAsync"/>); <see langword="null"/> when the credentials are not accepted, including a locked account.
    /// </summary>
    ValueTask<LoginOutcome?> AuthenticateAsync(
        string tenantId,
        string identifier,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a password sign-in with this identifier has to prove a person is making it, because it failed
    /// <paramref name="afterFailures"/> times or is locked. The answer does not depend on the identifier having an account.
    /// </summary>
    ValueTask<bool> NeedsHumanChallengeAsync(
        string tenantId,
        string identifier,
        int afterFailures,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(false);

    /// <summary>
    /// <see cref="AuthenticateAsync"/> for a caller who passed a human challenge: a lockout does not refuse them, so strangers who
    /// fail on purpose cannot keep the owner out.
    /// </summary>
    ValueTask<LoginOutcome?> AuthenticateHumanAsync(
        string tenantId,
        string identifier,
        string password,
        CancellationToken cancellationToken = default)
        => AuthenticateAsync(tenantId, identifier, password, cancellationToken);

    /// <summary>Resolves the account for a sign-in already verified by an external identity provider, creating or linking it as the command allows; <see langword="null"/> when it cannot be matched safely.</summary>
    ValueTask<UserAccessProfile?> AuthenticateExternalAsync(
        ExternalAuthenticationCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Opens a session for a user whose identity was already proven (external sign-in, finished MFA). <see langword="null"/> when the user has no active membership in the tenant.</summary>
    ValueTask<AuthenticationResult?> IssueSessionAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>The current access profile behind an access token, or <see langword="null"/> when the token is blank, unknown or expired.</summary>
    ValueTask<UserAccessProfile?> GetAccessProfileAsync(
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>The roles the user holds in the tenant; empty when the user or the membership is unknown.</summary>
    ValueTask<IReadOnlyList<string>> GetRolesAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Ends the session of the access token. Unknown tokens are ignored.</summary>
    ValueTask SignOutAsync(
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>Ends every session of the user in the tenant, for example after a password change or a removal from the tenant.</summary>
    ValueTask RevokeTenantSessionsAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Starts enrolling an authenticator app: returns the secret and the provisioning data. The factor is not active until <see cref="ConfirmMfaEnrollmentAsync"/> succeeds.</summary>
    /// <exception cref="InvalidOperationException">The user already has a second factor.</exception>
    /// <exception cref="KeyNotFoundException">The user does not exist.</exception>
    ValueTask<MfaEnrollmentResult> BeginMfaEnrollmentAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts enrolling a new authenticator for an account that already has a second factor, after checking a current code or a
    /// recovery code; the current factor works until the new one is confirmed. <see langword="null"/> for a wrong code.
    /// </summary>
    ValueTask<MfaEnrollmentResult?> BeginMfaReplacementAsync(
        string tenantId,
        string userId,
        string code,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<MfaEnrollmentResult?>(null);

    /// <summary>Activates the second factor when <paramref name="code"/> matches, and returns the recovery codes once; <see langword="null"/> for a wrong code.</summary>
    ValueTask<MfaEnrollmentConfirmation?> ConfirmMfaEnrollmentAsync(
        string tenantId,
        string userId,
        string code,
        CancellationToken cancellationToken = default);

    /// <summary>Turns the second factor off after checking <paramref name="code"/> (an authenticator or a recovery code); <see langword="false"/> when the code is wrong or no factor was active.</summary>
    ValueTask<bool> DisableMfaAsync(
        string tenantId,
        string userId,
        string code,
        CancellationToken cancellationToken = default);

    /// <summary>Completes a sign-in that returned an MFA challenge. The challenge is single use and expires; repeated wrong codes lock it. <see langword="null"/> for any failure.</summary>
    ValueTask<AuthenticationResult?> VerifyMfaChallengeAsync(
        string mfaChallengeCode,
        string code,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the display name of the signed-in user and returns the updated profile (null when the user is unknown).
    /// A host that replaces the authentication service and does not support it keeps this default, which the web API
    /// reports as "not available on this host".
    /// </summary>
    ValueTask<UserAccessProfile?> UpdateDisplayNameAsync(
        string tenantId,
        string userId,
        string displayName,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This authentication service does not support changing the display name.");

    /// <summary>
    /// Changes the local password of the signed-in user after verifying the current one, revokes every session of the
    /// user in the tenant and issues a fresh one for the caller. The default reports "not available on this host".
    /// </summary>
    ValueTask<PasswordChangeResult> ChangePasswordAsync(
        string tenantId,
        string userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This authentication service does not support changing the password.");

    /// <summary>
    /// Issues a single-use token that lets the user set a new password. Returns null when the account does not exist in the tenant, is
    /// not active or has no local password. The default reports "not available on this host".
    /// </summary>
    ValueTask<PasswordResetTicket?> CreatePasswordResetAsync(
        string tenantId,
        string userId,
        string issuedBy,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This authentication service does not support resetting passwords.");

    /// <summary>
    /// Sets a new password with a token of <see cref="CreatePasswordResetAsync"/> and revokes every session of the user in the tenant.
    /// The token works once and only while the password it was issued for is unchanged. No session is returned.
    /// </summary>
    ValueTask<PasswordChangeResult> ResetPasswordAsync(
        string tenantId,
        string token,
        string newPassword,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This authentication service does not support resetting passwords.");
}
