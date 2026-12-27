using Lari.AI.Core.Identity.OAuthServer;

namespace Lari.AI.Extensions.Web.OAuthServer;

/// <summary>Process-local <see cref="IOAuthServerStore"/>: links are lost on restart and are not shared by replicas.</summary>
public sealed class InMemoryOAuthServerStore : IOAuthServerStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, OAuthLinkClient> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, OAuthLinkGrant> _grants = [];
    private readonly Dictionary<(string Tenant, string User), string> _markers = [];

    /// <inheritdoc />
    public ValueTask<OAuthLinkClient?> GetClientAsync(string clientId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_clients.Values.FirstOrDefault(client => string.Equals(client.ClientId, clientId, StringComparison.Ordinal)));
        }
    }

    /// <inheritdoc />
    public ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_clients.GetValueOrDefault(tenantId));
        }
    }

    /// <inheritdoc />
    public ValueTask SaveClientAsync(OAuthLinkClient client, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _clients[client.TenantId] = client;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AddGrantAsync(OAuthLinkGrant grant, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _grants.Add(grant.Id, grant);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> GetGrantAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => Find(grant => grant.Id == id && grant.TenantId == tenantId);

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByAccessTokenAsync(string hash, CancellationToken cancellationToken = default)
        => Find(grant => grant.AccessTokenHash == hash);

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByRefreshTokenAsync(string hash, CancellationToken cancellationToken = default)
        => Find(grant => grant.RefreshTokenHash == hash || grant.PreviousRefreshTokenHash == hash);

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByCodeAsync(string hash, CancellationToken cancellationToken = default)
        => Find(grant => grant.CodeHash == hash);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<OAuthLinkGrant>> ListGrantsAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<OAuthLinkGrant> grants = _grants.Values
                .Where(grant => grant.TenantId == tenantId && (userId is null || grant.UserId == userId))
                .OrderByDescending(grant => grant.CreatedAt)
                .ToArray();
            return ValueTask.FromResult(grants);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryReplaceGrantAsync(OAuthLinkGrant grant, long expectedVersion, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(grant.Id, out var current) || current.Version != expectedVersion)
            {
                return ValueTask.FromResult(false);
            }

            _grants[grant.Id] = grant;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask SetUserMarkerAsync(string tenantId, string userId, string marker, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _markers[(tenantId, userId)] = marker;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<string?> GetUserMarkerAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_markers.GetValueOrDefault((tenantId, userId)));
        }
    }

    private ValueTask<OAuthLinkGrant?> Find(Func<OAuthLinkGrant, bool> match)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_grants.Values.FirstOrDefault(match));
        }
    }
}
