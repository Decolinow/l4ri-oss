using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>
/// A user store that keeps accounts in memory, for a single process. They are lost on restart.
/// </summary>
public sealed class InMemoryUserAccessStore : IUserAccessStore
{
    private readonly ConcurrentDictionary<string, UserAccessAccount> _accounts = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<bool> AnyAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_accounts.Values.Any(candidate =>
            candidate.Profile.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)));
    }

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByIdAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _accounts.TryGetValue(IdKey(tenantId, userId), out var account);
        return ValueTask.FromResult(account);
    }

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByEmailAsync(
        string tenantId,
        string email,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = _accounts.Values.FirstOrDefault(candidate =>
            candidate.Profile.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && candidate.Profile.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        return ValueTask.FromResult(account);
    }

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByUserNameAsync(
        string tenantId,
        string userName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = _accounts.Values.FirstOrDefault(candidate =>
            candidate.Profile.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && candidate.Profile.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
        return ValueTask.FromResult(account);
    }

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByExternalLoginAsync(
        string tenantId,
        string provider,
        string subject,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = _accounts.Values.FirstOrDefault(candidate =>
            candidate.Profile.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && candidate.ExternalLogins.Any(login =>
                login.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                && login.Subject.Equals(subject, StringComparison.Ordinal)));
        return ValueTask.FromResult(account);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profiles = _accounts.Values
            .Select(account => account.Profile)
            .Where(profile => profile.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(profile => profile.DisplayName)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<UserAccessProfile>>(profiles);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(UserAccessAccount account, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _accounts[IdKey(account.Profile.TenantId, account.Profile.UserId)] = account;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> SetActiveAsync(
        string tenantId,
        string userId,
        bool isActive,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = IdKey(tenantId, userId);
        while (_accounts.TryGetValue(key, out var current))
        {
            var changed = current with { Profile = current.Profile with { IsActive = isActive, UpdatedAt = updatedAt } };
            if (_accounts.TryUpdate(key, changed, current))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_accounts.TryRemove(IdKey(tenantId, userId), out _));
    }

    private static string IdKey(string tenantId, string userId) => $"{tenantId}:{userId}";
}

/// <summary>An authentication session store that keeps sessions in memory, for a single process.</summary>
public sealed class InMemoryAuthenticationSessionStore : IAuthenticationSessionStore
{
    private readonly ConcurrentDictionary<string, AuthenticationSession> _sessions = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask SetAsync(AuthenticationSession session, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sessions[session.TokenHash] = session;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<AuthenticationSession?> GetAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sessions.TryGetValue(tokenHash, out var session);
        if (session is not null && session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(tokenHash, out _);
            session = null;
        }

        return ValueTask.FromResult(session);
    }

    /// <inheritdoc />
    public ValueTask TouchAsync(string tokenHash, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_sessions.TryGetValue(tokenHash, out var session))
        {
            _sessions.TryUpdate(tokenHash, session with { ExpiresAt = expiresAt }, session);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AuthenticationSession>?> ListForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<AuthenticationSession>?>(
            [.. _sessions.Values.Where(session =>
                session.ExpiresAt > DateTimeOffset.UtcNow
                && session.UserId.Equals(userId, StringComparison.OrdinalIgnoreCase)
                && session.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))]);
    }

    /// <inheritdoc />
    public ValueTask DescribeAsync(
        string tokenHash,
        string? userAgent,
        string? network,
        DateTimeOffset seenAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_sessions.TryGetValue(tokenHash, out var session))
        {
            _sessions.TryUpdate(tokenHash, session with { UserAgent = userAgent, Network = network, LastSeenAt = seenAt }, session);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RevokeAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sessions.TryRemove(tokenHash, out _);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RevokeForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var session in _sessions.Values.Where(session =>
                     session.UserId.Equals(userId, StringComparison.OrdinalIgnoreCase)
                     && session.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
        {
            _sessions.TryRemove(session.TokenHash, out _);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>A system settings store that keeps the settings in memory, for a single process.</summary>
public sealed class InMemorySystemSettingsStore : ISystemSettingsStore
{
    private readonly ConcurrentDictionary<string, LariSystemSettings> _settings =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<LariSystemSettings> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = tenantId.Trim().ToLowerInvariant();
        return ValueTask.FromResult(
            _settings.GetOrAdd(
                normalizedTenant,
                LariSystemSettings.CreateDefault));
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        LariSystemSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _settings[settings.TenantId] = settings;
        return ValueTask.CompletedTask;
    }
}

/// <summary>A store of external sign-in codes that keeps them in memory, for a single process.</summary>
public sealed class InMemoryExternalSignInCodeStore : IExternalSignInCodeStore
{
    private readonly ConcurrentDictionary<string, ExternalSignInCode> _codes =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask SetAsync(
        ExternalSignInCode code,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _codes[code.CodeHash] = code;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<ExternalSignInCode?> RedeemAsync(
        string codeHash,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _codes.TryRemove(codeHash, out var code);
        return ValueTask.FromResult(
            code?.ExpiresAt > DateTimeOffset.UtcNow ? code : null);
    }
}
