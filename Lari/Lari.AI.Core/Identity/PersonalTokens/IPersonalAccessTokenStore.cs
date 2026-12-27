namespace Lari.AI.Core.Identity.PersonalTokens;

/// <summary>Stores personal access tokens (their hashes, never the values).</summary>
public interface IPersonalAccessTokenStore
{
    /// <summary>Adds a token.</summary>
    ValueTask CreateAsync(PersonalAccessToken token, CancellationToken cancellationToken = default);

    /// <summary>Finds a token by the hash of its value, in any tenant; <c>null</c> when none matches.</summary>
    ValueTask<PersonalAccessToken?> GetByHashAsync(string secretHash, CancellationToken cancellationToken = default);

    /// <summary>One token of the tenant by id; <c>null</c> when it does not exist there.</summary>
    ValueTask<PersonalAccessToken?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>The tokens of the tenant, newest first; only those of <paramref name="userId"/> when it is given.</summary>
    ValueTask<IReadOnlyList<PersonalAccessToken>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken = default);

    /// <summary>Revokes a token; <c>false</c> when it does not exist in the tenant or is already revoked.</summary>
    ValueTask<bool> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Records the last time the token was used.</summary>
    ValueTask TouchAsync(string tenantId, Guid id, DateTimeOffset at, CancellationToken cancellationToken = default);
}
