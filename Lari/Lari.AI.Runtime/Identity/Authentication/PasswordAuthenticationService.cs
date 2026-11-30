using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Identity.Authentication;

/// <summary>
/// The default <see cref="ILariAuthenticationService"/>: local password accounts with PBKDF2 hashes, opaque session tokens and TOTP second
/// factor, plus linking of externally verified identities.
/// <para>
/// Defaults: passwords of at least 8 characters, 120000 PBKDF2 iterations, sessions of 12 hours, a lockout of 15 minutes after 5 failed
/// sign-ins per tenant and identifier, MFA challenges of 5 minutes with 5 attempts, 8 recovery codes. Every password check runs the same
/// key derivation, also for unknown identifiers, so timing does not reveal which identifiers exist. An external sign-in is linked to an
/// existing local account only when that account has no password, because local registration does not verify the email.
/// </para>
/// </summary>
public sealed partial class PasswordAuthenticationService : ILariAuthenticationService
{
    private const int PasswordIterations = 120_000;
    private const int MinPasswordLength = 8;
    private const int MaxDisplayNameLength = 80;
    private const int MaxFailedLoginAttempts = 5;
    private const int MaxFailedMfaAttempts = 5;
    private const int RecoveryCodeCount = 8;
    private const string MfaIssuer = "LARI";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan LoginLockoutDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MfaChallengeLifetime = TimeSpan.FromMinutes(5);
    private readonly IUserAccessStore _users;
    private readonly IAuthenticationSessionStore _sessions;
    private readonly ILoginAttemptStore _loginAttempts;
    private readonly IExternalSignInCodeStore _mfaChallenges;
    private readonly ITenantMembershipStore _memberships;
    private readonly ISecretEncryptionService? _encryption;
    private readonly ISecurityAuditStore? _auditStore;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IEffectiveAccessResolver _accessResolver;
    private readonly SemaphoreSlim[] _attemptGates = CreateAttemptGates();

    // Decoy material for identifiers without a local password. The verifier is never
    // equal to a derived key, so these lookups always fail while still doing the same work.
    private static readonly byte[] DecoyPasswordSalt = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] DecoyPasswordVerifier = new byte[32];
    private const int AttemptGateCount = 64;

    /// <summary>Creates the service. Only the user and session stores are required.</summary>
    public PasswordAuthenticationService(
        IUserAccessStore users,
        IAuthenticationSessionStore sessions,
        ILoginAttemptStore? loginAttempts = null,
        IExternalSignInCodeStore? mfaChallenges = null,
        ISecretEncryptionService? encryption = null,
        ISecurityAuditStore? auditStore = null,
        ITenantMembershipStore? memberships = null,
        IPasswordHasher? passwordHasher = null,
        IEffectiveAccessResolver? accessResolver = null)
    {
        _users = users;
        _sessions = sessions;
        _loginAttempts = loginAttempts ?? new InMemoryLoginAttemptStore();
        _mfaChallenges = mfaChallenges ?? new InMemoryExternalSignInCodeStore();
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        // Without a registered resolver (a host that composes the service by hand) the built-in profiles still resolve; custom ones need the host's resolver.
        _accessResolver = accessResolver ?? new StoreEffectiveAccessResolver(_users, _memberships);
        _encryption = encryption;
        _auditStore = auditStore;
        _passwordHasher = passwordHasher ?? Pbkdf2PasswordHasher.Instance;
    }

    /// <inheritdoc />
    public ValueTask<bool> HasRegisteredUsersAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => _users.AnyAsync(NormalizeTenant(tenantId), cancellationToken);

    /// <inheritdoc />
    public async ValueTask<UserAccessProfile> RegisterAsync(
        RegisterUserCommand command,
        CancellationToken cancellationToken = default)
    {
        command.Validate();

        var tenantId = NormalizeTenant(command.TenantId);
        var email = NormalizeEmail(command.Email);
        var userName = NormalizeUserName(command.UserName ?? email.Split('@')[0]);
        ValidateUserName(userName);

        if (await _users.GetByEmailAsync(tenantId, email, cancellationToken) is not null)
        {
            throw new InvalidOperationException("An account with this email already exists.");
        }

        if (await _users.GetByUserNameAsync(tenantId, userName, cancellationToken) is not null)
        {
            throw new InvalidOperationException("This username is already in use.");
        }

        var now = DateTimeOffset.UtcNow;
        var salt = RandomNumberGenerator.GetBytes(32);
        var passwordHash = _passwordHasher.Hash(command.Password, salt, PasswordIterations);
        var profile = new UserAccessProfile(
            Guid.CreateVersion7().ToString(),
            tenantId,
            email,
            command.DisplayName.Trim(),
            // The access lives in the membership; the copy on the account stays empty and is never read for authorization.
            [],
            [],
            true,
            now,
            now)
        {
            UserName = userName,
            AuthenticationProviders = ["Password"]
        };

        await _users.UpsertAsync(
            new UserAccessAccount(
                profile,
                Convert.ToBase64String(passwordHash),
                Convert.ToBase64String(salt),
                PasswordIterations),
            cancellationToken);

        await _memberships.UpsertAsync(
            new TenantMembership(
                profile.UserId,
                profile.TenantId,
                [],
                HostLevelOnly(command.HostPermissions),
                IsActive: true,
                now,
                now)
            {
                ProfileIds = NormalizeIds(command.ProfileIds)
            },
            cancellationToken);

        return await GetMembershipProfileAsync(
                new UserAccessAccount(profile, string.Empty, string.Empty, 0),
                cancellationToken)
            ?? profile;
    }

    /// <summary>Counts one password sign-in attempt: success (the password was verified; a second factor may follow), failed or locked. Never the user.</summary>
    private static void RecordLogin(string outcome)
        => LariDiagnostics.AuthLoginCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public async ValueTask<LoginOutcome?> AuthenticateAsync(
        string tenantId,
        string identifier,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId)
            || string.IsNullOrWhiteSpace(identifier)
            || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var normalizedTenant = NormalizeTenant(tenantId);
        var attemptKey = LoginAttemptKey(normalizedTenant, identifier);
        var attemptState = await _loginAttempts.GetAsync(attemptKey, cancellationToken);
        if (attemptState?.LockedUntil is { } lockedUntil
            && lockedUntil > DateTimeOffset.UtcNow)
        {
            RecordLogin("locked");
            return null;
        }

        var account = await _users.GetByEmailAsync(
            normalizedTenant,
            NormalizeEmail(identifier),
            cancellationToken)
            ?? await _users.GetByUserNameAsync(
                normalizedTenant,
                NormalizeUserName(identifier),
                cancellationToken);

        // Always run the same key derivation, including for unknown identifiers and
        // accounts without a local password, so response timing does not reveal
        // which identifiers are registered.
        var hasLocalPassword =
            account is not null
            && !string.IsNullOrWhiteSpace(account.PasswordHash)
            && !string.IsNullOrWhiteSpace(account.PasswordSalt)
            && account.PasswordIterations > 0;
        var candidate = _passwordHasher.Hash(
            password,
            hasLocalPassword ? Convert.FromBase64String(account!.PasswordSalt) : DecoyPasswordSalt,
            hasLocalPassword ? account!.PasswordIterations : PasswordIterations);
        var expected = hasLocalPassword
            ? Convert.FromBase64String(account!.PasswordHash)
            : DecoyPasswordVerifier;
        var passwordMatches =
            hasLocalPassword
            && account!.Profile.IsActive
            && CryptographicOperations.FixedTimeEquals(candidate, expected);

        if (account is not null
            && passwordMatches
            && await _memberships.GetAsync(
                account.Profile.UserId,
                normalizedTenant,
                cancellationToken) is not { IsActive: true })
        {
            passwordMatches = false;
        }

        if (!passwordMatches)
        {
            // Track failures per (tenant, identifier) so unlimited password
            // guessing is no longer possible, regardless of whether the
            // identifier matched an existing account (a nonexistent account
            // and a wrong password must look the same to the caller).
            var (failedState, alreadyLocked) = await RecordFailedAttemptAsync(
                attemptKey,
                MaxFailedLoginAttempts,
                cancellationToken);
            if (alreadyLocked)
            {
                // Concurrent guesses that raced past the initial check are rejected
                // without moving the counter past the threshold.
                RecordLogin("locked");
                return null;
            }

            RecordLogin("failed");
            var failureCount = failedState!.FailureCount;
            var newLockedUntil = failedState.LockedUntil;
            await AuditAsync(
                normalizedTenant,
                account?.Profile.UserId,
                identifier,
                newLockedUntil is not null ? SecurityAuditAction.AccountLockedOut : SecurityAuditAction.LoginFailed,
                newLockedUntil is not null
                    ? $"Account locked out after {failureCount} failed attempts."
                    : "Invalid credentials.",
                cancellationToken);
            return null;
        }

        RecordLogin("success");
        await _loginAttempts.ResetAsync(attemptKey, cancellationToken);
        await AuditAsync(
            account!.Profile.TenantId,
            account.Profile.UserId,
            identifier,
            SecurityAuditAction.LoginSucceeded,
            "Password verified.",
            cancellationToken);

        if (account.MfaEnabled)
        {
            var challengeCode = CreateOpaqueToken();
            await _mfaChallenges.SetAsync(
                new ExternalSignInCode(
                    HashToken(challengeCode),
                    account.Profile.TenantId,
                    account.Profile.UserId,
                    DateTimeOffset.UtcNow.Add(MfaChallengeLifetime)),
                cancellationToken);
            return new LoginOutcome(Session: null, MfaChallengeCode: challengeCode);
        }

        var session = await IssueSessionAsync(
            account.Profile.TenantId,
            account.Profile.UserId,
            cancellationToken);
        return new LoginOutcome(session, MfaChallengeCode: null);
    }

    /// <inheritdoc />
    public async ValueTask<AuthenticationResult?> VerifyMfaChallengeAsync(
        string mfaChallengeCode,
        string code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mfaChallengeCode))
        {
            return null;
        }

        // Keyed by the challenge itself (not the account) so the limit applies to "guesses
        // against this one login attempt" — the same store/mechanism as password-lockout
        // (ILoginAttemptStore), just a distinct key namespace. Checked before redeeming so a
        // locked-out caller can't keep consuming/re-issuing the challenge via repeated guesses.
        var attemptKey = MfaAttemptKey(mfaChallengeCode);
        var attemptState = await _loginAttempts.GetAsync(attemptKey, cancellationToken);
        if (attemptState?.LockedUntil is { } lockedUntil && lockedUntil > DateTimeOffset.UtcNow)
        {
            return null;
        }

        var challenge = await _mfaChallenges.RedeemAsync(
            HashToken(mfaChallengeCode),
            cancellationToken);
        if (challenge is null)
        {
            return null;
        }

        var account = await _users.GetByIdAsync(
            challenge.TenantId,
            challenge.UserId,
            cancellationToken);
        if (account is null || !account.MfaEnabled || account.MfaSecret is null)
        {
            return null;
        }

        var (updatedAccount, verified) = VerifyMfaCode(account, code);
        if (!verified)
        {
            // The store only exposes a destructive redeem, so put the
            // challenge back: a mistyped TOTP digit shouldn't force the user
            // back through the password step within the challenge's
            // lifetime, only exhausting the code on an actual match.
            await _mfaChallenges.SetAsync(challenge, cancellationToken);

            var (failedState, alreadyLocked) = await RecordFailedAttemptAsync(
                attemptKey,
                MaxFailedMfaAttempts,
                cancellationToken);
            if (alreadyLocked)
            {
                return null;
            }

            var failureCount = failedState!.FailureCount;
            var newLockedUntil = failedState.LockedUntil;
            await AuditAsync(
                account.Profile.TenantId,
                account.Profile.UserId,
                account.Profile.Email,
                newLockedUntil is not null ? SecurityAuditAction.AccountLockedOut : SecurityAuditAction.MfaChallengeFailed,
                newLockedUntil is not null
                    ? $"MFA challenge locked out after {failureCount} failed attempts."
                    : "Invalid TOTP/recovery code.",
                cancellationToken);
            return null;
        }

        await _loginAttempts.ResetAsync(attemptKey, cancellationToken);
        if (updatedAccount is not null)
        {
            // A recovery code was consumed: persist its removal before
            // issuing the session, so a retry with the same code can never
            // succeed twice even if the session issuance below were to fail.
            await _users.UpsertAsync(updatedAccount, cancellationToken);
            await AuditAsync(
                account.Profile.TenantId,
                account.Profile.UserId,
                account.Profile.Email,
                SecurityAuditAction.MfaRecoveryCodeUsed,
                $"{updatedAccount.MfaRecoveryCodeHashes.Count} recovery code(s) remaining.",
                cancellationToken);
        }

        await AuditAsync(
            account.Profile.TenantId,
            account.Profile.UserId,
            account.Profile.Email,
            SecurityAuditAction.MfaChallengeSucceeded,
            "MFA challenge verified.",
            cancellationToken);
        return await IssueSessionAsync(account.Profile.TenantId, account.Profile.UserId, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<MfaEnrollmentResult> BeginMfaEnrollmentAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (_encryption is null)
        {
            throw new InvalidOperationException(
                "MFA requires ISecretEncryptionService to be configured on the host.");
        }

        var normalizedTenant = NormalizeTenant(tenantId);
        var account = await _users.GetByIdAsync(normalizedTenant, userId, cancellationToken)
            ?? throw new KeyNotFoundException("User not found.");

        var secret = Totp.GenerateSecret();
        var (cipherText, iv) = _encryption.Encrypt(secret);
        await _users.UpsertAsync(
            account with { PendingMfaSecret = new EncryptedValue(cipherText, iv) },
            cancellationToken);
        await AuditAsync(
            normalizedTenant,
            userId,
            account.Profile.Email,
            SecurityAuditAction.MfaEnrollmentStarted,
            "MFA enrollment started.",
            cancellationToken);

        return new MfaEnrollmentResult(
            secret,
            Totp.BuildOtpAuthUri(secret, account.Profile.Email, MfaIssuer));
    }

    /// <inheritdoc />
    public async ValueTask<MfaEnrollmentConfirmation?> ConfirmMfaEnrollmentAsync(
        string tenantId,
        string userId,
        string code,
        CancellationToken cancellationToken = default)
    {
        if (_encryption is null)
        {
            throw new InvalidOperationException(
                "MFA requires ISecretEncryptionService to be configured on the host.");
        }

        var normalizedTenant = NormalizeTenant(tenantId);
        var account = await _users.GetByIdAsync(normalizedTenant, userId, cancellationToken);
        if (account?.PendingMfaSecret is null)
        {
            return null;
        }

        var pendingSecret = _encryption.Decrypt(
            account.PendingMfaSecret.CipherText,
            account.PendingMfaSecret.Iv);
        if (!Totp.ValidateCode(pendingSecret, code))
        {
            return null;
        }

        var recoveryCodes = GenerateRecoveryCodes();
        await _users.UpsertAsync(
            account with
            {
                MfaSecret = account.PendingMfaSecret,
                PendingMfaSecret = null,
                MfaEnabled = true,
                MfaRecoveryCodeHashes = recoveryCodes.Select(HashToken).ToArray()
            },
            cancellationToken);
        await AuditAsync(
            normalizedTenant,
            userId,
            account.Profile.Email,
            SecurityAuditAction.MfaEnabled,
            "MFA enrollment confirmed.",
            cancellationToken);

        return new MfaEnrollmentConfirmation(recoveryCodes);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DisableMfaAsync(
        string tenantId,
        string userId,
        string code,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var account = await _users.GetByIdAsync(normalizedTenant, userId, cancellationToken);
        if (account is null || !account.MfaEnabled || account.MfaSecret is null)
        {
            return false;
        }

        var (_, verified) = VerifyMfaCode(account, code);
        if (!verified)
        {
            await AuditAsync(
                normalizedTenant,
                userId,
                account.Profile.Email,
                SecurityAuditAction.MfaChallengeFailed,
                "Invalid code on MFA disable attempt.",
                cancellationToken);
            return false;
        }

        await _users.UpsertAsync(
            account with
            {
                MfaEnabled = false,
                MfaSecret = null,
                PendingMfaSecret = null,
                MfaRecoveryCodeHashes = []
            },
            cancellationToken);
        await AuditAsync(
            normalizedTenant,
            userId,
            account.Profile.Email,
            SecurityAuditAction.MfaDisabled,
            "MFA disabled.",
            cancellationToken);
        return true;
    }

    /// <summary>
    /// Checks <paramref name="code"/> against the account's active TOTP
    /// secret, then its recovery codes. Returns the account with the
    /// matched recovery code removed when one was used (the caller is
    /// responsible for persisting it), or <see langword="null"/> for that
    /// element when a TOTP code matched directly (nothing to persist).
    /// </summary>
    private (UserAccessAccount? UpdatedAccount, bool Verified) VerifyMfaCode(UserAccessAccount account, string code)
    {
        if (account.MfaSecret is not null)
        {
            var secret = _encryption!.Decrypt(account.MfaSecret.CipherText, account.MfaSecret.Iv);
            if (Totp.ValidateCode(secret, code))
            {
                return (null, true);
            }
        }

        var normalizedCode = code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalizedCode.Length == 0)
        {
            return (null, false);
        }

        var codeHash = HashToken(normalizedCode);
        if (!account.MfaRecoveryCodeHashes.Contains(codeHash, StringComparer.Ordinal))
        {
            return (null, false);
        }

        var remaining = account.MfaRecoveryCodeHashes.Where(hash => hash != codeHash).ToArray();
        return (account with { MfaRecoveryCodeHashes = remaining }, true);
    }

    private static IReadOnlyList<string> GenerateRecoveryCodes()
        => Enumerable.Range(0, RecoveryCodeCount)
            .Select(_ => $"{RandomHex(4)}-{RandomHex(4)}".ToUpperInvariant())
            .ToArray();

    private static string RandomHex(int byteCount)
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount));

    private async ValueTask AuditAsync(
        string tenantId,
        string? userId,
        string identifier,
        SecurityAuditAction action,
        string detail,
        CancellationToken cancellationToken)
    {
        if (_auditStore is null)
        {
            return;
        }

        await _auditStore.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                tenantId,
                userId,
                identifier,
                action,
                detail,
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private static string LoginAttemptKey(string tenantId, string identifier)
        => $"{tenantId}:{identifier.Trim().ToLowerInvariant()}";

    // Prefixed distinctly from LoginAttemptKey so the two lockout counters (password guesses
    // vs. MFA challenge guesses) never collide in the shared ILoginAttemptStore key namespace.
    private static string MfaAttemptKey(string mfaChallengeCode)
        => $"mfa:{HashToken(mfaChallengeCode)}";

    /// <inheritdoc />
    public async ValueTask<UserAccessProfile?> AuthenticateExternalAsync(
        ExternalAuthenticationCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.TenantId)
            || string.IsNullOrWhiteSpace(command.Provider)
            || string.IsNullOrWhiteSpace(command.Subject)
            || string.IsNullOrWhiteSpace(command.Email))
        {
            return null;
        }

        var tenantId = NormalizeTenant(command.TenantId);
        var provider = NormalizeProvider(command.Provider);
        var email = NormalizeEmail(command.Email);
        var account = await _users.GetByExternalLoginAsync(
            tenantId,
            provider,
            command.Subject,
            cancellationToken);

        if (account is null)
        {
            var byEmail = await _users.GetByEmailAsync(tenantId, email, cancellationToken);
            if (byEmail is not null)
            {
                // An account that has a local password was not necessarily
                // created by the owner of this email: local registration has
                // no email verification. Silently attaching a freshly-verified
                // external login to it would let an attacker who
                // pre-registered the victim's email keep control of the
                // account after the real owner signs in with a verified
                // provider. Only auto-link when the existing account has no
                // password (it was itself created through a verified external
                // provider), so linking only ever merges two
                // externally-verified identities; otherwise refuse outright
                // instead of falling through to create a second,
                // email-colliding account.
                if (!string.IsNullOrEmpty(byEmail.PasswordHash))
                {
                    return null;
                }

                account = byEmail;
            }
        }

        if (account is null)
        {
            if (!command.AllowRegistration)
            {
                return null;
            }

            var userName = await CreateAvailableUserNameAsync(
                tenantId,
                command.UserName ?? email.Split('@')[0],
                cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var profile = new UserAccessProfile(
                Guid.CreateVersion7().ToString(),
                tenantId,
                email,
                string.IsNullOrWhiteSpace(command.DisplayName)
                    ? userName
                    : command.DisplayName.Trim(),
                [],
                [],
                true,
                now,
                now)
            {
                UserName = userName,
                AuthenticationProviders = [provider]
            };
            account = new UserAccessAccount(profile, string.Empty, string.Empty, 0)
            {
                ExternalLogins = [new ExternalLogin(provider, command.Subject, now)]
            };
        }
        else
        {
            if (!account.Profile.IsActive)
            {
                return null;
            }

            var existingLogin = account.ExternalLogins.Any(login =>
                login.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                && login.Subject.Equals(command.Subject, StringComparison.Ordinal));
            var now = DateTimeOffset.UtcNow;
            account = account with
            {
                Profile = account.Profile with
                {
                    UpdatedAt = now,
                    AuthenticationProviders = account.Profile.AuthenticationProviders
                        .Append(provider)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                },
                ExternalLogins = existingLogin
                    ? account.ExternalLogins
                    : account.ExternalLogins
                        .Append(new ExternalLogin(provider, command.Subject, now))
                        .ToArray()
            };
        }

        await _users.UpsertAsync(account, cancellationToken);
        // The membership (and with it the profiles the user holds) is written only when there is none: signing in again must never reset
        // what an administrator assigned.
        if (await _memberships.GetAsync(account.Profile.UserId, account.Profile.TenantId, cancellationToken) is null)
        {
            await _memberships.UpsertAsync(
                new TenantMembership(
                    account.Profile.UserId,
                    account.Profile.TenantId,
                    [],
                    [],
                    IsActive: account.Profile.IsActive,
                    account.Profile.CreatedAt,
                    account.Profile.UpdatedAt)
                {
                    ProfileIds = NormalizeIds(command.ProfileIds)
                },
                cancellationToken);
        }

        if (!existingAccountAlreadyLinked(account, provider, command.Subject))
        {
            await AuditAsync(
                tenantId,
                account.Profile.UserId,
                email,
                SecurityAuditAction.ExternalLoginLinked,
                $"Linked external provider '{provider}'.",
                cancellationToken);
        }

        return await GetMembershipProfileAsync(account, cancellationToken) ?? account.Profile;

        static bool existingAccountAlreadyLinked(UserAccessAccount updated, string provider, string subject)
            => updated.ExternalLogins.Count(login =>
                login.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                && login.Subject.Equals(subject, StringComparison.Ordinal)) > 1;
    }

    /// <inheritdoc />
    public async ValueTask<AuthenticationResult?> IssueSessionAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var account = await _users.GetByIdAsync(
            NormalizeTenant(tenantId),
            userId,
            cancellationToken);
        var profile = account is null
            ? null
            : await GetMembershipProfileAsync(account, cancellationToken);
        if (profile is null)
        {
            return null;
        }

        var accessToken = CreateOpaqueToken();
        var expiresAt = DateTimeOffset.UtcNow.Add(SessionLifetime);
        await _sessions.SetAsync(
            new AuthenticationSession(
                HashToken(accessToken),
                profile.UserId,
                profile.TenantId,
                DateTimeOffset.UtcNow,
                expiresAt),
            cancellationToken);
        return new AuthenticationResult(accessToken, expiresAt, profile);
    }

    /// <inheritdoc />
    public async ValueTask<UserAccessProfile?> GetAccessProfileAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        var session = await _sessions.GetAsync(HashToken(accessToken), cancellationToken);
        if (session is null || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        var account = await _users.GetByIdAsync(
            session.TenantId,
            session.UserId,
            cancellationToken);
        return account is null
            ? null
            : await GetMembershipProfileAsync(account, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> GetRolesAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var account = await _users.GetByIdAsync(
            NormalizeTenant(tenantId),
            userId,
            cancellationToken);
        var profile = account is null
            ? null
            : await GetMembershipProfileAsync(account, cancellationToken);
        return profile?.Roles ?? [];
    }

    /// <inheritdoc />
    public async ValueTask<UserAccessProfile?> UpdateDisplayNameAsync(
        string tenantId,
        string userId,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var trimmed = displayName?.Trim() ?? string.Empty;
        if (trimmed.Length is < 1 or > MaxDisplayNameLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"The name must be 1 to {MaxDisplayNameLength} characters long and contain no control characters.");
        }

        var account = await _users.GetByIdAsync(normalizedTenant, userId, cancellationToken);
        if (account is null || !account.Profile.IsActive)
        {
            return null;
        }

        var previous = account.Profile.DisplayName;
        var updated = account with
        {
            Profile = account.Profile with { DisplayName = trimmed, UpdatedAt = DateTimeOffset.UtcNow }
        };
        await _users.UpsertAsync(updated, cancellationToken);
        await AuditAsync(
            normalizedTenant,
            userId,
            userId,
            SecurityAuditAction.ProfileUpdated,
            $"Display name changed from '{previous}' to '{trimmed}'.",
            cancellationToken);
        return await GetMembershipProfileAsync(updated, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<PasswordChangeResult> ChangePasswordAsync(
        string tenantId,
        string userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var account = await _users.GetByIdAsync(normalizedTenant, userId, cancellationToken);
        if (account is null || !account.Profile.IsActive)
        {
            return new PasswordChangeResult(null, PasswordChangeFailure.InvalidCurrentPassword, "The current password is not correct.");
        }

        var hasLocalPassword =
            !string.IsNullOrWhiteSpace(account.PasswordHash)
            && !string.IsNullOrWhiteSpace(account.PasswordSalt)
            && account.PasswordIterations > 0;
        if (!hasLocalPassword)
        {
            await AuditAsync(normalizedTenant, userId, userId, SecurityAuditAction.PasswordChangeFailed,
                "The account has no local password.", cancellationToken);
            return new PasswordChangeResult(null, PasswordChangeFailure.NoLocalPassword,
                "This account signs in through an external provider and has no local password.");
        }

        // The same lockout as a sign-in, under its own key: a stolen session cannot be used to guess the password.
        var attemptKey = $"pwd:{normalizedTenant}:{userId}";
        var attemptState = await _loginAttempts.GetAsync(attemptKey, cancellationToken);
        if (attemptState?.LockedUntil is { } lockedUntil && lockedUntil > DateTimeOffset.UtcNow)
        {
            return new PasswordChangeResult(null, PasswordChangeFailure.InvalidCurrentPassword,
                "Too many wrong attempts. Try again later.");
        }

        var candidate = _passwordHasher.Hash(
            currentPassword ?? string.Empty,
            Convert.FromBase64String(account.PasswordSalt),
            account.PasswordIterations);
        if (!CryptographicOperations.FixedTimeEquals(candidate, Convert.FromBase64String(account.PasswordHash)))
        {
            var (failedState, alreadyLocked) = await RecordFailedAttemptAsync(
                attemptKey, MaxFailedLoginAttempts, cancellationToken);
            await AuditAsync(normalizedTenant, userId, userId, SecurityAuditAction.PasswordChangeFailed,
                "The current password was wrong.", cancellationToken);
            return new PasswordChangeResult(null, PasswordChangeFailure.InvalidCurrentPassword,
                alreadyLocked || failedState?.LockedUntil is not null
                    ? "Too many wrong attempts. Try again later."
                    : "The current password is not correct.");
        }

        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < MinPasswordLength)
        {
            await AuditAsync(normalizedTenant, userId, userId, SecurityAuditAction.PasswordChangeFailed,
                "The new password does not meet the policy.", cancellationToken);
            return new PasswordChangeResult(null, PasswordChangeFailure.PolicyViolation,
                $"The new password must have at least {MinPasswordLength} characters.");
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            await AuditAsync(normalizedTenant, userId, userId, SecurityAuditAction.PasswordChangeFailed,
                "The new password is the same as the current one.", cancellationToken);
            return new PasswordChangeResult(null, PasswordChangeFailure.PolicyViolation,
                "The new password must be different from the current one.");
        }

        await _loginAttempts.ResetAsync(attemptKey, cancellationToken);
        var salt = RandomNumberGenerator.GetBytes(32);
        var hash = _passwordHasher.Hash(newPassword, salt, PasswordIterations);
        await _users.UpsertAsync(
            account with
            {
                PasswordHash = Convert.ToBase64String(hash),
                PasswordSalt = Convert.ToBase64String(salt),
                PasswordIterations = PasswordIterations,
                Profile = account.Profile with { UpdatedAt = DateTimeOffset.UtcNow }
            },
            cancellationToken);

        // Every session of the user in this tenant ends, the caller's included; the caller gets a fresh one.
        await _sessions.RevokeForUserTenantAsync(userId, normalizedTenant, cancellationToken);
        var session = await IssueSessionAsync(normalizedTenant, userId, cancellationToken);
        await AuditAsync(normalizedTenant, userId, userId, SecurityAuditAction.PasswordChanged,
            "Password changed; the other sessions were revoked.", cancellationToken);
        return new PasswordChangeResult(session, null);
    }

    /// <inheritdoc />
    public ValueTask SignOutAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
        => _sessions.RevokeAsync(HashToken(accessToken), cancellationToken);

    /// <inheritdoc />
    public ValueTask RevokeTenantSessionsAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _sessions.RevokeForUserTenantAsync(
            userId,
            NormalizeTenant(tenantId),
            cancellationToken);

    private async ValueTask<UserAccessProfile?> GetMembershipProfileAsync(
        UserAccessAccount account,
        CancellationToken cancellationToken)
    {
        if (!account.Profile.IsActive)
        {
            return null;
        }

        // The effective access (profiles, roles, permissions) comes from the resolver; the copy persisted on the account is never read.
        var access = await _accessResolver.ResolveAsync(
            account.Profile.TenantId,
            account.Profile.UserId,
            cancellationToken);
        return access is null
            ? null
            : account.Profile with
            {
                Roles = access.Roles,
                Permissions = access.Permissions,
                ProfileIds = access.ProfileIds,
                Profiles = access.Profiles
            };
    }

    /// <summary>Returns the upper-case hexadecimal SHA-256 of the token.</summary>
    public static string HashToken(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Creates a random token of 48 bytes, encoded as unpadded base64.</summary>
    public static string CreateOpaqueToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private async ValueTask<string> CreateAvailableUserNameAsync(
        string tenantId,
        string preferred,
        CancellationToken cancellationToken)
    {
        var baseName = NormalizeUserName(preferred);
        if (!UserNamePattern().IsMatch(baseName))
        {
            baseName = "user";
        }

        for (var suffix = 0; suffix < 1000; suffix++)
        {
            var candidate = suffix == 0 ? baseName : $"{baseName}-{suffix}";
            if (await _users.GetByUserNameAsync(tenantId, candidate, cancellationToken) is null)
            {
                return candidate;
            }
        }

        return $"user-{Guid.CreateVersion7():N}"[..21];
    }

    /// <summary>
    /// Records one failed guess for <paramref name="attemptKey"/>. The read-modify-write runs
    /// under a per-key gate so parallel guesses each observe the previous increment. Returns
    /// <c>alreadyLocked</c> when the key was locked by a concurrent guess, in which case the
    /// counter is left unchanged.
    /// </summary>
    private async ValueTask<(LoginAttemptState? State, bool AlreadyLocked)> RecordFailedAttemptAsync(
        string attemptKey,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var gate = _attemptGates[(int)((uint)attemptKey.GetHashCode() % AttemptGateCount)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await _loginAttempts.GetAsync(attemptKey, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (current?.LockedUntil is { } lockedUntil && lockedUntil > now)
            {
                return (current, true);
            }

            var failureCount = (current?.FailureCount ?? 0) + 1;
            var lockedUntilNow = failureCount >= maxAttempts
                ? now.Add(LoginLockoutDuration)
                : (DateTimeOffset?)null;
            var state = new LoginAttemptState(failureCount, lockedUntilNow);
            await _loginAttempts.SetAsync(attemptKey, state, cancellationToken);
            return (state, false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static SemaphoreSlim[] CreateAttemptGates()
    {
        var gates = new SemaphoreSlim[AttemptGateCount];
        for (var index = 0; index < gates.Length; index++)
        {
            gates[index] = new SemaphoreSlim(1, 1);
        }

        return gates;
    }

    private static string NormalizeTenant(string tenantId)
        => tenantId.Trim().ToLowerInvariant();

    private static string NormalizeEmail(string email)
        => email.Trim().ToLowerInvariant();

    private static string NormalizeUserName(string userName)
        => userName.Trim().ToLowerInvariant();

    private static string NormalizeProvider(string provider)
        => provider.Trim().ToLowerInvariant() switch
        {
            "google" => "Google",
            "github" => "GitHub",
            _ => provider.Trim()
        };

    private static IReadOnlyList<string> NormalizeIds(IReadOnlyList<string>? values)
        => values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray()
            ?? [];

    private static IReadOnlyList<string> HostLevelOnly(IReadOnlyList<string>? values)
        => NormalizeIds(values).Where(LariPermissionCatalog.IsHostLevel).ToArray();

    private static void ValidateUserName(string userName)
    {
        if (!UserNamePattern().IsMatch(userName))
        {
            throw new ArgumentException(
                "The username must be 3 to 32 characters and use only letters, numbers, period, hyphen, or underscore.");
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserNamePattern();
}
