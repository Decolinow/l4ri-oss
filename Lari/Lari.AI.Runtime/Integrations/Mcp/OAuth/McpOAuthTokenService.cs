using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
    // Shorter than LockExpiry, so a refresh that was sent ends while its lock is still held.
    private static readonly TimeSpan SentRefreshTimeout = TimeSpan.FromSeconds(30);

    private readonly McpOAuthOptions _options;
    private readonly IMcpOAuthStore _store;
    private readonly IntegrationSecrets _secrets;
    private readonly McpOAuthTokenClient _client;
    private readonly McpOAuthAuditor _auditor;
    private readonly IDistributedLockService? _locks;
    private readonly McpSessionPool? _pool;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Gate> _local = new(StringComparer.Ordinal);
    private readonly object _localLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFailure = new(StringComparer.Ordinal);

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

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

    /// <summary>The subject of the connection the whole tenant shares.</summary>
    public static string SubjectFor(string tenantId) => tenantId;

    /// <summary>Whether each user of the server has their own connection.</summary>
    public static bool IsPerUser(McpServerRecord server) => server.OAuth?.ConnectionMode == McpOAuthConnectionMode.User;

    /// <summary>
    /// The subject of the connection a call of <paramref name="userId"/> uses: the tenant's for a shared server, the user's own for
    /// a per-user server, and <c>null</c> for a per-user server without a user (there is no connection such a call may use).
    /// The user id is hashed, so it is safe inside a secret key and two ids never meet, whatever their characters or case.
    /// </summary>
    public static string? SubjectFor(McpServerRecord server, string tenantId, string? userId)
        => !IsPerUser(server)
            ? SubjectFor(tenantId)
            : string.IsNullOrWhiteSpace(userId)
                ? null
                : "user-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)));

    /// <summary>
    /// How many connections the service keeps bookkeeping for right now: those with a refresh in progress or waiting, and those whose
    /// last failure is newer than <see cref="MinimumRetrySpacing"/>. It returns to 0 when the work is done.
    /// </summary>
    public int TrackedRefreshKeys
    {
        get
        {
            lock (_localLock)
            {
                return _local.Count + _lastFailure.Count;
            }
        }
    }

    /// <summary>Whether OAuth sign-in is enabled.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>
    /// Returns the id of the shared connection of the server for the tenant; <c>null</c> when there is none.
    /// </summary>
    public async ValueTask<Guid?> GetConnectionIdAsync(string tenantId, Guid serverId, CancellationToken cancellationToken)
        => (await _store.GetConnectionAsync(tenantId, serverId, SubjectFor(tenantId), cancellationToken).ConfigureAwait(false))?.ConnectionId;

    /// <summary>The id of the connection a call of the user uses; <c>null</c> when there is none.</summary>
    public async ValueTask<Guid?> GetConnectionIdAsync(string tenantId, McpServerRecord server, string? userId, CancellationToken cancellationToken)
        => SubjectFor(server, tenantId, userId) is { } subject
            ? (await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false))?.ConnectionId
            : null;

    /// <summary>
    /// Returns the access token to send to <paramref name="server"/>: the stored one, refreshed first when it expires within the
    /// skew. Throws <see cref="McpOAuthAuthorizationRequiredException"/> when the server has to be authorized. A per-user server
    /// gives no token here; use the overload with the user.
    /// </summary>
    public ValueTask<string> GetAccessTokenAsync(string tenantId, McpServerRecord server, CancellationToken cancellationToken)
        => GetAccessTokenAsync(tenantId, server, null, cancellationToken);

    /// <summary>
    /// Returns the access token of a call of <paramref name="userId"/>: the user's own for a per-user server, the tenant's
    /// otherwise.
    /// </summary>
    public async ValueTask<string> GetAccessTokenAsync(
        string tenantId, McpServerRecord server, string? userId, CancellationToken cancellationToken)
    {
        var (connection, tokens) = await LoadAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
        if (NeedsRefresh(tokens))
        {
            if (string.IsNullOrEmpty(tokens.RefreshToken))
            {
                if (tokens.ExpiresAt is { } expires && expires <= _clock.GetUtcNow())
                {
                    await MarkNeedsAuthorizationAsync(connection, server, "The access token expired and the authorization server issued no refresh token.", null, cancellationToken)
                        .ConfigureAwait(false);
                    throw McpOAuthAuthorizationRequiredException.For(server, again: true);
                }

                return tokens.AccessToken;
            }

            tokens = await RefreshAsync(tenantId, server, userId, rejected: null, cancellationToken).ConfigureAwait(false);
        }

        return tokens.AccessToken;
    }

    /// <summary>
    /// The server answered <c>401</c> to <paramref name="rejectedAccessToken"/>. Returns true when a different (fresh) token is now
    /// stored and the request may be repeated once; false when the connection has no refresh token.
    /// </summary>
    public ValueTask<bool> RefreshAfterRejectionAsync(
        string tenantId, McpServerRecord server, string rejectedAccessToken, CancellationToken cancellationToken)
        => RefreshAfterRejectionAsync(tenantId, server, rejectedAccessToken, null, cancellationToken);

    /// <summary>The same for the connection a call of <paramref name="userId"/> uses.</summary>
    public async ValueTask<bool> RefreshAfterRejectionAsync(
        string tenantId, McpServerRecord server, string rejectedAccessToken, string? userId, CancellationToken cancellationToken)
    {
        var (_, tokens) = await LoadAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(tokens.AccessToken, rejectedAccessToken, StringComparison.Ordinal))
        {
            // Another request (or replica) already replaced the token.
            return true;
        }

        if (string.IsNullOrEmpty(tokens.RefreshToken))
        {
            return false;
        }

        var refreshed = await RefreshAsync(tenantId, server, userId, rejectedAccessToken, cancellationToken).ConfigureAwait(false);
        return !string.Equals(refreshed.AccessToken, rejectedAccessToken, StringComparison.Ordinal);
    }

    /// <summary>The server answered <c>403 insufficient_scope</c>: the connection needs an authorization with a larger scope set.</summary>
    public ValueTask RecordInsufficientScopeAsync(
        string tenantId, McpServerRecord server, IReadOnlyList<string> requiredScopes, CancellationToken cancellationToken)
        => RecordInsufficientScopeAsync(tenantId, server, requiredScopes, null, cancellationToken);

    /// <summary>The same for the connection a call of <paramref name="userId"/> uses.</summary>
    public async ValueTask RecordInsufficientScopeAsync(
        string tenantId, McpServerRecord server, IReadOnlyList<string> requiredScopes, string? userId, CancellationToken cancellationToken)
    {
        var connection = SubjectFor(server, tenantId, userId) is { } subject
            ? await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false)
            : null;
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
        string tenantId, McpServerRecord server, string? userId, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            throw new McpOAuthDisabledException();
        }

        // The server is the tenant's own: a record of another tenant gives nothing.
        var subject = string.Equals(server.TenantId, tenantId, StringComparison.Ordinal) ? SubjectFor(server, tenantId, userId) : null;
        var connection = subject is null
            ? null
            : await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false);
        if (server.OAuth is null || connection is null || connection.Status == McpOAuthConnectionStatus.NotConnected)
        {
            throw McpOAuthAuthorizationRequiredException.For(server, again: false);
        }

        if (connection.Status != McpOAuthConnectionStatus.Connected || string.IsNullOrEmpty(connection.TokenSecretKey))
        {
            throw McpOAuthAuthorizationRequiredException.For(server, again: true);
        }

        // The token is sent only to the address it was issued for.
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var url)
            || !string.Equals(connection.ResourceUri, McpOAuthUris.Canonical(url), StringComparison.Ordinal))
        {
            await MarkNeedsAuthorizationAsync(connection, server, "The address of the server changed since it was authorized.", null, cancellationToken).ConfigureAwait(false);
            throw McpOAuthAuthorizationRequiredException.For(server, again: true);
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
            throw McpOAuthAuthorizationRequiredException.For(server, again: true);
        }

        return (connection, tokens);
    }

    private bool NeedsRefresh(McpOAuthTokenSet tokens)
        => tokens.ExpiresAt is { } expires && expires - _clock.GetUtcNow() <= TimeSpan.FromSeconds(_options.RefreshSkewSeconds);

    private async Task<McpOAuthTokenSet> RefreshAsync(
        string tenantId, McpServerRecord server, string? userId, string? rejected, CancellationToken cancellationToken)
    {
        var key = RefreshKey(tenantId, server.Id, SubjectFor(server, tenantId, userId)!);
        DropOldFailures();
        if (_lastFailure.TryGetValue(key, out var failedAt) && _clock.GetUtcNow() - failedAt < MinimumRetrySpacing)
        {
            McpOAuthAuditor.CountRefresh("skipped", "recent_failure");
            throw new McpOAuthException(
                $"MCP server '{server.Name}': the last token refresh failed a moment ago and is not repeated yet. Try again shortly.");
        }

        var gate = EnterGate(key);
        try
        {
            var held = await gate.Semaphore.WaitAsync(LockWait, cancellationToken).ConfigureAwait(false);
            if (!held)
            {
                return await ReadOrFailAsync(tenantId, server, userId, rejected, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await RefreshHoldingGateAsync(tenantId, server, userId, rejected, key, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            LeaveGate(key, gate);
        }
    }

    /// <summary>
    /// Holds the refresh lock of one connection, so that whoever removes the connection does not interleave with a refresh. When
    /// the lock is not obtained in time the caller goes on without it: a refresh re-reads the connection before it writes.
    /// </summary>
    internal async Task<IAsyncDisposable> LockConnectionAsync(string tenantId, Guid serverId, string subject, CancellationToken cancellationToken)
    {
        var key = RefreshKey(tenantId, serverId, subject);
        var gate = EnterGate(key);
        var holder = new ConnectionLock(this, key, gate);
        try
        {
            holder.HoldsGate = await gate.Semaphore.WaitAsync(LockWait, cancellationToken).ConfigureAwait(false);
            if (holder.HoldsGate && _locks is not null)
            {
                holder.Handle = await AcquireAsync(key, cancellationToken).ConfigureAwait(false);
            }

            return holder;
        }
        catch
        {
            await holder.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ConnectionLock(McpOAuthTokenService owner, string key, Gate gate) : IAsyncDisposable
    {
        public bool HoldsGate;
        public IDistributedLockHandle? Handle;

        public async ValueTask DisposeAsync()
        {
            await ReleaseQuietlyAsync(Handle).ConfigureAwait(false);
            if (HoldsGate)
            {
                gate.Semaphore.Release();
            }

            owner.LeaveGate(key, gate);
        }
    }

    private static string RefreshKey(string tenantId, Guid serverId, string subject) => $"{tenantId}:{serverId:N}:{subject}";

    private static async ValueTask ReleaseQuietlyAsync(IDistributedLockHandle? handle)
    {
        if (handle is null)
        {
            return;
        }

        try
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The lock expires on its own.
        }
    }

    // The stored connection when it is still the one that was read; null after a disconnect, a cleanup or a new authorization.
    private async Task<McpOAuthConnection?> ReadSameConnectionAsync(McpOAuthConnection connection, CancellationToken cancellationToken)
    {
        var current = await _store.GetConnectionAsync(connection.TenantId, connection.ServerId, connection.Subject, cancellationToken).ConfigureAwait(false);
        return current is not null && current.ConnectionId == connection.ConnectionId && current.Status != McpOAuthConnectionStatus.NotConnected
            ? current
            : null;
    }

    // One gate per connection while somebody uses it; the last user removes it, so the dictionary never grows with the number of
    // connections the process has ever seen. The count is changed only under the lock, so a gate is never removed while it is wanted.
    private Gate EnterGate(string key)
    {
        lock (_localLock)
        {
            if (!_local.TryGetValue(key, out var gate))
            {
                gate = new Gate();
                _local[key] = gate;
            }

            gate.Users++;
            return gate;
        }
    }

    private void LeaveGate(string key, Gate gate)
    {
        lock (_localLock)
        {
            if (--gate.Users == 0)
            {
                _local.Remove(key);
            }
        }
    }

    // A failure time only matters for MinimumRetrySpacing; older entries are dropped so the dictionary does not keep one entry per
    // connection that ever failed.
    private void DropOldFailures()
    {
        var now = _clock.GetUtcNow();
        foreach (var (failedKey, failedAt) in _lastFailure)
        {
            if (now - failedAt >= MinimumRetrySpacing)
            {
                _lastFailure.TryRemove(new KeyValuePair<string, DateTimeOffset>(failedKey, failedAt));
            }
        }
    }

    private async Task<McpOAuthTokenSet> RefreshHoldingGateAsync(
        string tenantId, McpServerRecord server, string? userId, string? rejected, string key, CancellationToken cancellationToken)
    {
        IDistributedLockHandle? handle = null;
        try
        {
            if (_locks is not null)
            {
                handle = await AcquireAsync(key, cancellationToken).ConfigureAwait(false);
                if (handle is null)
                {
                    return await ReadOrFailAsync(tenantId, server, userId, rejected, cancellationToken).ConfigureAwait(false);
                }
            }

            // Re-read under the lock: another replica may have refreshed (and rotated the refresh token) while this one waited.
            var (connection, tokens) = await LoadAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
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
                throw McpOAuthAuthorizationRequiredException.For(server, again: true);
            }

            return await RefreshUnderLockAsync(tenantId, server, connection, tokens, handle, key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseQuietlyAsync(handle).ConfigureAwait(false);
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

        // From here the authorization server may rotate the refresh token, so a caller that goes away (an aborted request) must not
        // stop the exchange or the write of its answer: the new token would be lost. A timeout of its own bounds the rest.
        cancellationToken.ThrowIfCancellationRequested();
        using var sent = new CancellationTokenSource(SentRefreshTimeout, _clock);
        cancellationToken = sent.Token;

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
        catch (OperationCanceledException) when (sent.IsCancellationRequested)
        {
            _lastFailure[key] = _clock.GetUtcNow();
            McpOAuthAuditor.CountRefresh("failure", "transient");
            throw new McpOAuthException($"MCP server '{server.Name}': the token could not be refreshed right now (timeout). Try again shortly.");
        }
        catch (McpOAuthTokenException exception) when (exception.IsTransient)
        {
            _lastFailure[key] = _clock.GetUtcNow();
            McpOAuthAuditor.CountRefresh("failure", "transient");
            throw new McpOAuthException($"MCP server '{server.Name}': the token could not be refreshed right now ({exception.Code}). Try again shortly.");
        }
        catch (McpOAuthTokenException exception)
        {
            // Another replica may have rotated the refresh token while this one was calling the server (the old token is then
            // refused): read the stored tokens again before sending the administrator to authorize again.
            if (connection.TokenSecretKey is { } storedKey
                && await TryReadAsync(tenantId, storedKey, cancellationToken).ConfigureAwait(false) is { } latest
                && !string.Equals(latest.RefreshToken, tokens.RefreshToken, StringComparison.Ordinal))
            {
                McpOAuthAuditor.CountRefresh("skipped", "rotated_elsewhere");
                return latest;
            }

            _lastFailure[key] = _clock.GetUtcNow();
            McpOAuthAuditor.CountRefresh("failure", exception.Code);
            await MarkNeedsAuthorizationAsync(
                connection,
                server,
                $"The authorization server refused the refresh ({exception.Code}).",
                null,
                cancellationToken).ConfigureAwait(false);
            throw McpOAuthAuthorizationRequiredException.For(server, again: true);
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

        // The connection may have been removed while the authorization server was answering: writing would connect it again.
        var latestConnection = await ReadSameConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (latestConnection is null)
        {
            McpOAuthAuditor.CountRefresh("skipped", "disconnected");
            if (connection is { RevocationEndpoint: { } revocationEndpoint, ClientId: { } clientId })
            {
                using var timeout = new CancellationTokenSource(LockWait);
                try
                {
                    await _client.TryRevokeAsync(
                        revocationEndpoint, clientId, clientSecret, connection.TokenAuthMethod,
                        fresh.RefreshToken ?? fresh.AccessToken, fresh.RefreshToken is null ? "access_token" : "refresh_token", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or McpOAuthException)
                {
                    // Revocation is best effort.
                }
            }

            throw McpOAuthAuthorizationRequiredException.For(server, again: false);
        }

        // Persist before the request that needed the token continues.
        await StoreRefreshedAsync(tenantId, connection.TokenSecretKey!, fresh, server, cancellationToken).ConfigureAwait(false);
        var scopes = response.Scope is { } text ? McpOAuthUris.SplitScopes(text) : connection.GrantedScopes;
        await _store.UpsertConnectionAsync(
            latestConnection with
            {
                AccessTokenExpiresAt = fresh.ExpiresAt,
                LastRefreshAt = now,
                HasRefreshToken = !string.IsNullOrEmpty(fresh.RefreshToken),
                GrantedScopes = scopes.Count > 0 ? scopes : connection.GrantedScopes,
                LastError = latestConnection.Status == McpOAuthConnectionStatus.Connected ? null : latestConnection.LastError,
                UpdatedAt = now
            },
            cancellationToken).ConfigureAwait(false);
        McpOAuthAuditor.CountRefresh("success", "ok");
        return fresh;
    }

    // The authorization server may already have rotated the refresh token, so a failed write is repeated a few times before giving up.
    private async Task StoreRefreshedAsync(
        string tenantId, string secretKey, McpOAuthTokenSet fresh, McpServerRecord server, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _secrets.StoreOAuthAsync(tenantId, secretKey, fresh, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                if (attempt >= StoreAttempts)
                {
                    McpOAuthAuditor.CountRefresh("failure", "store_failed");
                    throw new McpOAuthException(
                        $"MCP server '{server.Name}': the token was refreshed but could not be saved. Try again shortly; if it keeps failing, authorize the server again.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), _clock, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private const int StoreAttempts = 3;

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
        string tenantId, McpServerRecord server, string? userId, string? rejected, CancellationToken cancellationToken)
    {
        var (_, tokens) = await LoadAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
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
        // Never brings back a connection that was removed after it was read.
        if (await ReadSameConnectionAsync(connection, cancellationToken).ConfigureAwait(false) is not { } stored)
        {
            return;
        }

        connection = stored;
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
