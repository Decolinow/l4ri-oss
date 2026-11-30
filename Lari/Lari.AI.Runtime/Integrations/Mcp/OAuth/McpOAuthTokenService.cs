using System.Collections.Concurrent;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// Gives a remote MCP server request its access token and keeps the token fresh: reads the connection and the sealed token
/// secret, refreshes before expiry (or after a <c>401</c>), and serialises a refresh per connection across threads and replicas
/// (<c>mcp-oauth-refresh:&lt;tenant&gt;:&lt;server&gt;:&lt;subject&gt;</c>), re-reading the token after the lock because another
/// replica may already have rotated the refresh token. Failures that need a person set the status to
/// <c>NeedsAuthorization</c> and are audited; a network error or a <c>5xx</c> changes nothing and is not retried in a loop.
/// </summary>
public sealed class McpOAuthTokenService
{
    /// <summary>Minimum time between two refresh attempts of one connection after a failure.</summary>
    public static readonly TimeSpan MinimumRetrySpacing = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockExpiry = TimeSpan.FromSeconds(45);

    private readonly McpOAuthOptions _options;
    private readonly IMcpOAuthStore _store;
    private readonly IntegrationSecrets _secrets;
    private readonly McpOAuthTokenClient _client;
    private readonly McpOAuthAuditor _auditor;
    private readonly IDistributedLockService? _locks;
    private readonly McpSessionPool? _pool;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _local = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFailure = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the service from the options, store, secrets, token client and audit; the lock service, session pool and clock are optional.
    /// </summary>
    public McpOAuthTokenService(
        McpOAuthOptions options,
        IMcpOAuthStore store,
        IntegrationSecrets secrets,
        McpOAuthTokenClient client,
        McpOAuthAuditor auditor,
        IDistributedLockService? locks = null,
        McpSessionPool? pool = null,
        TimeProvider? clock = null)
    {
        _options = options;
        _store = store;
        _secrets = secrets;
        _client = client;
        _auditor = auditor;
        _locks = locks;
        _pool = pool;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The subject of a connection: the tenant in this release (one connection per server, made by an administrator).</summary>
    public static string SubjectFor(string tenantId) => tenantId;

    /// <summary>Whether OAuth sign-in is enabled.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>
    /// Returns the id of the connection of the server for the tenant; <c>null</c> when there is none.
    /// </summary>
    public async ValueTask<Guid?> GetConnectionIdAsync(string tenantId, Guid serverId, CancellationToken cancellationToken)
        => (await _store.GetConnectionAsync(tenantId, serverId, SubjectFor(tenantId), cancellationToken).ConfigureAwait(false))?.ConnectionId;

    /// <summary>
    /// Returns the access token to send to <paramref name="server"/>: the stored one, refreshed first when it expires within the
    /// skew. Throws <see cref="McpOAuthAuthorizationRequiredException"/> when an administrator must authorize the server.
    /// </summary>
    public async ValueTask<string> GetAccessTokenAsync(string tenantId, McpServerRecord server, CancellationToken cancellationToken)
    {
        var (connection, tokens) = await LoadAsync(tenantId, server, cancellationToken).ConfigureAwait(false);
        if (NeedsRefresh(tokens))
        {
            if (string.IsNullOrEmpty(tokens.RefreshToken))
            {
                if (tokens.ExpiresAt is { } expires && expires <= _clock.GetUtcNow())
                {
                    await MarkNeedsAuthorizationAsync(connection, server, "The access token expired and the authorization server issued no refresh token.", null, cancellationToken)
                        .ConfigureAwait(false);
                    throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
                }

                return tokens.AccessToken;
            }

            tokens = await RefreshAsync(tenantId, server, rejected: null, cancellationToken).ConfigureAwait(false);
        }

        return tokens.AccessToken;
    }

    /// <summary>
    /// The server answered <c>401</c> to <paramref name="rejectedAccessToken"/>. Returns true when a different (fresh) token is now
    /// stored and the request may be repeated once; false when the connection has no refresh token.
    /// </summary>
    public async ValueTask<bool> RefreshAfterRejectionAsync(
        string tenantId, McpServerRecord server, string rejectedAccessToken, CancellationToken cancellationToken)
    {
        var (_, tokens) = await LoadAsync(tenantId, server, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(tokens.AccessToken, rejectedAccessToken, StringComparison.Ordinal))
        {
            // Another request (or replica) already replaced the token.
            return true;
        }

        if (string.IsNullOrEmpty(tokens.RefreshToken))
        {
            return false;
        }

        var refreshed = await RefreshAsync(tenantId, server, rejectedAccessToken, cancellationToken).ConfigureAwait(false);
        return !string.Equals(refreshed.AccessToken, rejectedAccessToken, StringComparison.Ordinal);
    }

    /// <summary>The server answered <c>403 insufficient_scope</c>: the connection needs an authorization with a larger scope set.</summary>
    public async ValueTask RecordInsufficientScopeAsync(
        string tenantId, McpServerRecord server, IReadOnlyList<string> requiredScopes, CancellationToken cancellationToken)
    {
        var connection = await _store.GetConnectionAsync(tenantId, server.Id, SubjectFor(tenantId), cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return;
        }

        var required = requiredScopes.Count > 0
            ? requiredScopes
            : connection.RequiredScopes;
        await MarkNeedsAuthorizationAsync(
            connection,
            server,
            required.Count > 0
                ? "The server requires more scopes than were granted: " + string.Join(' ', required)
                : "The server requires more scopes than were granted.",
            required,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(McpOAuthConnection Connection, McpOAuthTokenSet Tokens)> LoadAsync(
        string tenantId, McpServerRecord server, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            throw new McpOAuthDisabledException();
        }

        var connection = await _store.GetConnectionAsync(tenantId, server.Id, SubjectFor(tenantId), cancellationToken).ConfigureAwait(false);
        if (server.OAuth is null || connection is null || connection.Status == McpOAuthConnectionStatus.NotConnected)
        {
            throw new McpOAuthAuthorizationRequiredException(server.Name, again: false);
        }

        if (connection.Status != McpOAuthConnectionStatus.Connected || string.IsNullOrEmpty(connection.TokenSecretKey))
        {
            throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
        }

        // The token is sent only to the address it was issued for.
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var url)
            || !string.Equals(connection.ResourceUri, McpOAuthUris.Canonical(url), StringComparison.Ordinal))
        {
            await MarkNeedsAuthorizationAsync(connection, server, "The address of the server changed since it was authorized.", null, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
        }

        McpOAuthTokenSet tokens;
        try
        {
            tokens = await _secrets.ResolveOAuthAsync(tenantId, connection.TokenSecretKey, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Missing, not decryptable (a restore with another key) or not a token document: only a new authorization helps.
            await MarkNeedsAuthorizationAsync(connection, server, "The stored token could not be read.", null, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
        }

        return (connection, tokens);
    }

    private bool NeedsRefresh(McpOAuthTokenSet tokens)
        => tokens.ExpiresAt is { } expires && expires - _clock.GetUtcNow() <= TimeSpan.FromSeconds(_options.RefreshSkewSeconds);

    private async Task<McpOAuthTokenSet> RefreshAsync(
        string tenantId, McpServerRecord server, string? rejected, CancellationToken cancellationToken)
    {
        var key = $"{tenantId}:{server.Id:N}:{SubjectFor(tenantId)}";
        if (_lastFailure.TryGetValue(key, out var failedAt) && _clock.GetUtcNow() - failedAt < MinimumRetrySpacing)
        {
            McpOAuthAuditor.CountRefresh("skipped", "recent_failure");
            throw new McpOAuthException(
                $"MCP server '{server.Name}': the last token refresh failed a moment ago and is not repeated yet. Try again shortly.");
        }

        var gate = _local.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        var held = await gate.WaitAsync(LockWait, cancellationToken).ConfigureAwait(false);
        if (!held)
        {
            return await ReadOrFailAsync(tenantId, server, rejected, cancellationToken).ConfigureAwait(false);
        }

        IDistributedLockHandle? handle = null;
        try
        {
            if (_locks is not null)
            {
                handle = await AcquireAsync(key, cancellationToken).ConfigureAwait(false);
                if (handle is null)
                {
                    return await ReadOrFailAsync(tenantId, server, rejected, cancellationToken).ConfigureAwait(false);
                }
            }

            // Re-read under the lock: another replica may have refreshed (and rotated the refresh token) while this one waited.
            var (connection, tokens) = await LoadAsync(tenantId, server, cancellationToken).ConfigureAwait(false);
            var satisfied = rejected is null
                ? !NeedsRefresh(tokens)
                : !string.Equals(tokens.AccessToken, rejected, StringComparison.Ordinal);
            if (satisfied)
            {
                return tokens;
            }

            if (string.IsNullOrEmpty(tokens.RefreshToken))
            {
                await MarkNeedsAuthorizationAsync(connection, server, "The authorization server issued no refresh token.", null, cancellationToken).ConfigureAwait(false);
                throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
            }

            return await RefreshUnderLockAsync(tenantId, server, connection, tokens, handle, key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (handle is not null)
            {
                try
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The lock expires on its own.
                }
            }

            gate.Release();
        }
    }

    private async Task<McpOAuthTokenSet> RefreshUnderLockAsync(
        string tenantId,
        McpServerRecord server,
        McpOAuthConnection connection,
        McpOAuthTokenSet tokens,
        IDistributedLockHandle? handle,
        string key,
        CancellationToken cancellationToken)
    {
        string? clientSecret = null;
        if (!string.IsNullOrEmpty(connection.ClientSecretKey))
        {
            try
            {
                clientSecret = await _secrets.ResolveAsync(tenantId, connection.ClientSecretKey, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                McpOAuthAuditor.CountRefresh("failure", "client_secret_unreadable");
                throw new McpOAuthException($"MCP server '{server.Name}': the client secret of the connection could not be read.");
            }
        }

        McpOAuthTokenResponse response;
        try
        {
            response = await _client.RefreshAsync(
                connection.TokenEndpoint ?? string.Empty,
                connection.ClientId ?? string.Empty,
                clientSecret,
                connection.TokenAuthMethod,
                tokens.RefreshToken!,
                connection.ResourceUri ?? string.Empty,
                cancellationToken).ConfigureAwait(false);
        }
        catch (McpOAuthTokenException exception) when (exception.IsTransient)
        {
            _lastFailure[key] = _clock.GetUtcNow();
            McpOAuthAuditor.CountRefresh("failure", "transient");
            throw new McpOAuthException($"MCP server '{server.Name}': the token could not be refreshed right now ({exception.Code}). Try again shortly.");
        }
        catch (McpOAuthTokenException exception)
        {
            _lastFailure[key] = _clock.GetUtcNow();
            McpOAuthAuditor.CountRefresh("failure", exception.Code);
            await MarkNeedsAuthorizationAsync(
                connection,
                server,
                $"The authorization server refused the refresh ({exception.Code}).",
                null,
                cancellationToken).ConfigureAwait(false);
            throw new McpOAuthAuthorizationRequiredException(server.Name, again: true);
        }

        _lastFailure.TryRemove(key, out _);
        var now = _clock.GetUtcNow();
        var epoch = handle?.FencingToken ?? 0;
        var fresh = new McpOAuthTokenSet(
            response.AccessToken,
            // A refresh answer without a new refresh token keeps the old one; with one (rotation) it replaces it.
            response.RefreshToken ?? tokens.RefreshToken,
            response.ExpiresInSeconds is { } seconds ? now.AddSeconds(seconds) : null,
            "Bearer",
            epoch);

        if (epoch > 0
            && connection.TokenSecretKey is { } secretKey
            && await TryReadAsync(tenantId, secretKey, cancellationToken).ConfigureAwait(false) is { } current
            && current.Epoch > epoch)
        {
            // A holder with a newer lease already wrote: this one was paused past its lock expiry and must not overwrite it.
            McpOAuthAuditor.CountRefresh("skipped", "fenced");
            return current;
        }

        // Persist before the request that needed the token continues.
        await _secrets.StoreOAuthAsync(tenantId, connection.TokenSecretKey!, fresh, cancellationToken).ConfigureAwait(false);
        var scopes = response.Scope is { } text ? McpOAuthUris.SplitScopes(text) : connection.GrantedScopes;
        await _store.UpsertConnectionAsync(
            connection with
            {
                Status = McpOAuthConnectionStatus.Connected,
                AccessTokenExpiresAt = fresh.ExpiresAt,
                LastRefreshAt = now,
                HasRefreshToken = !string.IsNullOrEmpty(fresh.RefreshToken),
                GrantedScopes = scopes.Count > 0 ? scopes : connection.GrantedScopes,
                LastError = null,
                UpdatedAt = now
            },
            cancellationToken).ConfigureAwait(false);
        McpOAuthAuditor.CountRefresh("success", "ok");
        return fresh;
    }

    private async Task<McpOAuthTokenSet?> TryReadAsync(string tenantId, string secretKey, CancellationToken cancellationToken)
    {
        try
        {
            return await _secrets.ResolveOAuthAsync(tenantId, secretKey, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // A caller that cannot get the lock in time re-reads once and, when the token is still stale, fails without refreshing.
    private async Task<McpOAuthTokenSet> ReadOrFailAsync(
        string tenantId, McpServerRecord server, string? rejected, CancellationToken cancellationToken)
    {
        var (_, tokens) = await LoadAsync(tenantId, server, cancellationToken).ConfigureAwait(false);
        var satisfied = rejected is null
            ? !NeedsRefresh(tokens)
            : !string.Equals(tokens.AccessToken, rejected, StringComparison.Ordinal);
        if (satisfied)
        {
            return tokens;
        }

        McpOAuthAuditor.CountRefresh("skipped", "lock_timeout");
        throw new McpOAuthException($"MCP server '{server.Name}': another node is refreshing the token. Try again shortly.");
    }

    private async Task<IDistributedLockHandle?> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var name = "mcp-oauth-refresh:" + key;
        var deadline = _clock.GetUtcNow() + LockWait;
        while (true)
        {
            var handle = await _locks!.AcquireLockAsync(name, LockExpiry, cancellationToken).ConfigureAwait(false);
            if (handle is not null)
            {
                return handle;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sets the connection to <c>NeedsAuthorization</c>, audits it once and drops the pooled sessions of the server.</summary>
    public async ValueTask MarkNeedsAuthorizationAsync(
        McpOAuthConnection connection,
        McpServerRecord server,
        string reason,
        IReadOnlyList<string>? requiredScopes,
        CancellationToken cancellationToken)
    {
        var already = connection.Status == McpOAuthConnectionStatus.NeedsAuthorization && requiredScopes is null;
        var updated = connection with
        {
            Status = McpOAuthConnectionStatus.NeedsAuthorization,
            LastError = reason,
            RequiredScopes = requiredScopes ?? connection.RequiredScopes,
            UpdatedAt = _clock.GetUtcNow()
        };
        await _store.UpsertConnectionAsync(updated, cancellationToken).ConfigureAwait(false);
        if (_pool is not null)
        {
            await _pool.InvalidateServerAsync(connection.TenantId, server.Id).ConfigureAwait(false);
        }

        if (!already)
        {
            await _auditor.RecordAsync(
                SecurityAuditAction.McpOAuthReauthorizationRequired,
                connection.TenantId,
                null,
                server.Id,
                server.Name,
                IssuerHost(connection.Issuer),
                connection.GrantedScopes,
                reason).ConfigureAwait(false);
        }
    }

    internal static string? IssuerHost(string? issuer)
        => Uri.TryCreate(issuer, UriKind.Absolute, out var uri) ? uri.Host : null;
}
