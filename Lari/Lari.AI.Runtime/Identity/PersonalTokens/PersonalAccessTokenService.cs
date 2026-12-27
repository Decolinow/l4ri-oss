using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.PersonalTokens;

/// <summary>Limits of personal access tokens.</summary>
public sealed class PersonalAccessTokenOptions
{
    /// <summary>The lifetime used when the caller gives none. Default 30 days.</summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The longest lifetime a token may have. Default 365 days.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(365);

    /// <summary>The most active tokens one user may hold. Default 20.</summary>
    public int MaxActiveTokensPerUser { get; set; } = 20;
}

/// <summary>The outcome of creating a token: the token or the reason it was refused.</summary>
public sealed record PersonalAccessTokenCreateResult(PersonalAccessTokenCreated? Created, string? Error);

/// <summary>A request authenticated by a personal access token: the limited profile and the id of the token.</summary>
public sealed record PersonalTokenPrincipal(UserAccessProfile Profile, Guid TokenId);

/// <summary>The outcome of revoking a token.</summary>
public enum PersonalAccessTokenRevokeResult
{
    /// <summary>The token is revoked.</summary>
    Revoked,

    /// <summary>No such token in the tenant, or it is already revoked.</summary>
    NotFound,

    /// <summary>The token belongs to another user and the caller is not allowed to revoke it.</summary>
    Forbidden
}

/// <summary>
/// Creates, lists, revokes and authenticates personal access tokens. A token is <c>lpt_</c> followed by 43 characters of random data; only
/// its SHA-256 hash is stored, so a leaked database does not leak a usable token. The token acts as its owner but never with more than the
/// permissions it was created with, and never with more than the owner holds now: permissions removed from the owner stop working at once.
/// A token carries no role, so nothing granted by role alone applies to it.
/// </summary>
public sealed class PersonalAccessTokenService
{
    /// <summary>The start of every token value.</summary>
    public const string ValuePrefix = "lpt_";

    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly IPersonalAccessTokenStore _store;
    private readonly IEffectiveAccessResolver _access;
    private readonly ISecurityAuditStore? _audit;
    private readonly PersonalAccessTokenOptions _options;
    private readonly TimeProvider _time;
    private readonly IPermissionCatalog? _catalog;

    /// <summary>Creates the service.</summary>
    public PersonalAccessTokenService(
        IPersonalAccessTokenStore store,
        IEffectiveAccessResolver access,
        ISecurityAuditStore? audit = null,
        PersonalAccessTokenOptions? options = null,
        TimeProvider? timeProvider = null,
        IPermissionCatalog? catalog = null)
    {
        _store = store;
        _access = access;
        _audit = audit;
        _options = options ?? new PersonalAccessTokenOptions();
        _time = timeProvider ?? TimeProvider.System;
        _catalog = catalog;
    }

    /// <summary>Whether a bearer value has the shape of a personal access token (so the handler can route it here).</summary>
    public static bool LooksLikeToken(string? value)
        => value is { Length: > 4 } && value.StartsWith(ValuePrefix, StringComparison.Ordinal);

    /// <summary>The stored hash of a token value.</summary>
    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Creates a token for the user. The permissions must all be held by the user now; the lifetime defaults to
    /// <see cref="PersonalAccessTokenOptions.DefaultLifetime"/> and may not exceed <see cref="PersonalAccessTokenOptions.MaxLifetime"/>.
    /// </summary>
    public async ValueTask<PersonalAccessTokenCreateResult> CreateAsync(
        string tenantId, string userId, string? name, IReadOnlyList<string>? permissions, TimeSpan? lifetime, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80 || name.Any(char.IsControl))
        {
            return Refuse("The name must be 1 to 80 characters long and contain no control characters.");
        }

        var wanted = (permissions ?? []).Select(p => p?.Trim() ?? string.Empty).Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            return Refuse("A token needs at least one permission.");
        }

        var span = lifetime ?? _options.DefaultLifetime;
        if (span <= TimeSpan.Zero || span > _options.MaxLifetime)
        {
            return Refuse($"The lifetime must be between 1 second and {(int)_options.MaxLifetime.TotalDays} days.");
        }

        var access = await _access.ResolveAsync(tenantId, userId, cancellationToken);
        if (access is null)
        {
            return Refuse("The user has no access in this tenant.");
        }

        var holds = await OwnerHoldsAsync(access, tenantId, cancellationToken);
        var notHeld = wanted.Where(p => !holds(p)).ToList();
        if (notHeld.Count > 0)
        {
            return Refuse("A token cannot have a permission its owner does not hold: " + string.Join(", ", notHeld) + ".");
        }

        var now = _time.GetUtcNow();
        var active = (await _store.ListAsync(tenantId, userId, cancellationToken)).Count(t => t.IsActive(now));
        if (active >= _options.MaxActiveTokensPerUser)
        {
            return Refuse($"A user may hold at most {_options.MaxActiveTokensPerUser} active tokens; revoke one first.");
        }

        var value = ValuePrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var token = new PersonalAccessToken(
            Guid.CreateVersion7(), tenantId, userId, name, value[..8], Hash(value), wanted, now, now + span);
        await _store.CreateAsync(token, cancellationToken);
        await AuditAsync(tenantId, userId, token.Id.ToString(), SecurityAuditAction.PersonalTokenCreated,
            JsonSerializer.Serialize(new { name, permissions = wanted, expiresAt = token.ExpiresAt }), cancellationToken);
        return new PersonalAccessTokenCreateResult(new PersonalAccessTokenCreated(token, value), null);
    }

    /// <summary>The tokens of one user (never their values), newest first.</summary>
    public ValueTask<IReadOnlyList<PersonalAccessToken>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => _store.ListAsync(Normalize(tenantId), userId, cancellationToken);

    /// <summary>Every token of the tenant, for an administrator.</summary>
    public ValueTask<IReadOnlyList<PersonalAccessToken>> ListAllAsync(string tenantId, CancellationToken cancellationToken = default)
        => _store.ListAsync(Normalize(tenantId), null, cancellationToken);

    /// <summary>Revokes a token. Its owner may; so may a caller the host allows to revoke any token (<paramref name="mayRevokeOthers"/>).</summary>
    public async ValueTask<PersonalAccessTokenRevokeResult> RevokeAsync(
        string tenantId, Guid id, string actorUserId, bool mayRevokeOthers, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        var token = await _store.GetAsync(tenantId, id, cancellationToken);
        if (token is null || token.RevokedAt is not null)
        {
            return PersonalAccessTokenRevokeResult.NotFound;
        }

        if (!string.Equals(token.UserId, actorUserId, StringComparison.Ordinal) && !mayRevokeOthers)
        {
            return PersonalAccessTokenRevokeResult.Forbidden;
        }

        if (!await _store.RevokeAsync(tenantId, id, actorUserId, _time.GetUtcNow(), cancellationToken))
        {
            return PersonalAccessTokenRevokeResult.NotFound;
        }

        await AuditAsync(tenantId, actorUserId, id.ToString(), SecurityAuditAction.PersonalTokenRevoked,
            JsonSerializer.Serialize(new { owner = token.UserId, revokedBy = actorUserId }), cancellationToken);
        return PersonalAccessTokenRevokeResult.Revoked;
    }

    /// <summary>
    /// Resolves a token value to the limited profile it acts as; <c>null</c> when the value is unknown, revoked or expired, or its owner has
    /// no access any more. The permissions are the ones of the token that the owner still holds.
    /// </summary>
    public async ValueTask<PersonalTokenPrincipal?> AuthenticateAsync(string value, CancellationToken cancellationToken = default)
    {
        if (!LooksLikeToken(value) || value.Length > 128)
        {
            return null;
        }

        var token = await _store.GetByHashAsync(Hash(value), cancellationToken);
        var now = _time.GetUtcNow();
        if (token is null || !token.IsActive(now))
        {
            return null;
        }

        var access = await _access.ResolveAsync(token.TenantId, token.UserId, cancellationToken);
        if (access is null)
        {
            return null;
        }

        var permissions = token.Permissions.Where(await OwnerHoldsAsync(access, token.TenantId, cancellationToken)).ToList();
        if (token.LastUsedAt is null || now - token.LastUsedAt > TouchInterval)
        {
            await _store.TouchAsync(token.TenantId, token.Id, now, cancellationToken);
        }

        var profile = new UserAccessProfile(
            access.UserId, access.TenantId, access.Email, access.DisplayName, [], permissions, true, token.CreatedAt, now)
        {
            UserName = access.UserName
        };
        return new PersonalTokenPrincipal(profile, token.Id);
    }

    // An Administrator passes the module routes by role, without carrying the permission. A token has no role, so the permissions of the
    // tenant catalogue that an Administrator may grant count as held by them too (never a grant-restricted or platform one).
    private async ValueTask<Func<string, bool>> OwnerHoldsAsync(EffectiveAccess access, string tenantId, CancellationToken cancellationToken)
    {
        if (_catalog is null || !access.IsAdministrator)
        {
            return access.Holds;
        }

        var catalog = await _catalog.GetAsync(tenantId, cancellationToken);
        return permission => access.Holds(permission)
            || (catalog.ContainsTenantLevel(permission)
                && !catalog.IsRestrictedGrant(permission)
                && !LariPermissionCatalog.IsPlatformNamespace(permission));
    }

    private static PersonalAccessTokenCreateResult Refuse(string error) => new(null, error);

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async ValueTask AuditAsync(string tenantId, string? userId, string identifier, SecurityAuditAction action, string detail, CancellationToken cancellationToken)
    {
        if (_audit is not null)
        {
            await _audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, userId, identifier, action, detail, _time.GetUtcNow()), cancellationToken);
        }
    }
}
