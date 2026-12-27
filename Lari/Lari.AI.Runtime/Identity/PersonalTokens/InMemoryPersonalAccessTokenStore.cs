using System.Collections.Concurrent;
using Lari.AI.Core.Identity.PersonalTokens;

namespace Lari.AI.Runtime.Identity.PersonalTokens;

/// <summary>A personal access token store that keeps the tokens in memory, for a single process.</summary>
public sealed class InMemoryPersonalAccessTokenStore : IPersonalAccessTokenStore
{
    private readonly ConcurrentDictionary<Guid, PersonalAccessToken> _tokens = new();

    /// <inheritdoc />
    public ValueTask CreateAsync(PersonalAccessToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        _tokens[token.Id] = token;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<PersonalAccessToken?> GetByHashAsync(string secretHash, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_tokens.Values.FirstOrDefault(t => string.Equals(t.SecretHash, secretHash, StringComparison.Ordinal)));

    /// <inheritdoc />
    public ValueTask<PersonalAccessToken?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_tokens.TryGetValue(id, out var token) && Same(token.TenantId, tenantId) ? token : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<PersonalAccessToken>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<PersonalAccessToken>>(
            _tokens.Values
                .Where(t => Same(t.TenantId, tenantId) && (string.IsNullOrWhiteSpace(userId) || t.UserId == userId))
                .OrderByDescending(t => t.CreatedAt)
                .ToList());

    /// <inheritdoc />
    public ValueTask<bool> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        while (_tokens.TryGetValue(id, out var token) && Same(token.TenantId, tenantId) && token.RevokedAt is null)
        {
            if (_tokens.TryUpdate(id, token with { RevokedAt = at, RevokedBy = revokedBy }, token))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public ValueTask TouchAsync(string tenantId, Guid id, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        while (_tokens.TryGetValue(id, out var token) && Same(token.TenantId, tenantId))
        {
            if (_tokens.TryUpdate(id, token with { LastUsedAt = at }, token))
            {
                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
