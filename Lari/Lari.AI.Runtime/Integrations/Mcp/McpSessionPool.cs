using Lari.AI.Core.Integrations.Mcp;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// Identifies one pooled MCP session. The tenant is part of the key because a pooled process holds that tenant's secrets in its
/// environment; the fingerprint says how the process was launched, so a changed command or a rotated secret starts a new one.
/// </summary>
/// <param name="TenantId">The tenant that owns the server.</param>
/// <param name="ServerId">The server record.</param>
/// <param name="LaunchFingerprint">A hash of the command, arguments, working directory and environment after substitution.</param>
public sealed record McpSessionKey(string TenantId, Guid ServerId, string LaunchFingerprint)
{
    /// <summary>
    /// Whose credential the session carries, for a server where each user has their own connection; empty for a session every
    /// user of the tenant may use.
    /// </summary>
    public string Subject { get; init; } = string.Empty;
}

/// <summary>
/// Keeps started MCP clients between calls so a server is not launched for every tool call and a server that holds state
/// between calls works. A session serves one call at a time. An idle session is disposed after <c>idleTime</c>, and a session
/// whose call failed is disposed at once.
/// </summary>
public sealed class McpSessionPool : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultIdleTime = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _idleTime;
    private readonly int _maxSessions;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<McpSessionKey, Session> _sessions = new();
    private bool _disposed;

    /// <summary>
    /// Creates the pool. Idle sessions are closed after <paramref name="idleTime"/> (the default idle time when <c>null</c>); at most <paramref name="maxSessions"/> (at least 1) are kept.
    /// </summary>
    public McpSessionPool(TimeSpan? idleTime = null, int maxSessions = 32, TimeProvider? clock = null)
    {
        _idleTime = idleTime ?? DefaultIdleTime;
        _maxSessions = Math.Max(1, maxSessions);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The number of sessions that are currently held.</summary>
    public int Count => _sessions.Count;

    /// <summary>
    /// Waits for the session of <paramref name="key"/> to be free (creating it with <paramref name="create"/> when there is none)
    /// and hands it out. Dispose the lease to give it back; call <see cref="McpSessionLease.MarkFaulted"/> first when the call
    /// failed so the session is not reused.
    /// </summary>
    public async ValueTask<McpSessionLease> RentAsync(
        McpSessionKey key,
        Func<CancellationToken, Task<IMcpClient>> create,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EvictIdleAsync(key).ConfigureAwait(false);

        while (true)
        {
            var session = _sessions.GetOrAdd(key, static _ => new Session());
            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (session.Retired)
            {
                // Another caller evicted it while this one was waiting; start over with a fresh session.
                session.Gate.Release();
                continue;
            }

            try
            {
                session.Client ??= await create(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await RetireAsync(key, session).ConfigureAwait(false);
                session.Gate.Release();
                throw;
            }

            await EnforceLimitAsync(key).ConfigureAwait(false);
            return new McpSessionLease(this, key, session);
        }
    }

    /// <summary>
    /// Disposes the idle sessions of a server on this process (after a disconnect, a re-authorization or a reconfiguration). A
    /// session that is serving a call is left to finish; the pool key of the next call differs when the connection changed.
    /// </summary>
    public async ValueTask InvalidateServerAsync(string tenantId, Guid serverId)
    {
        foreach (var (key, session) in _sessions.ToArray())
        {
            if (key.TenantId == tenantId && key.ServerId == serverId && session.Client is not null
                && await session.Gate.WaitAsync(0).ConfigureAwait(false))
            {
                try
                {
                    await RetireAsync(key, session).ConfigureAwait(false);
                }
                finally
                {
                    session.Gate.Release();
                }
            }
        }
    }

    private async ValueTask EvictIdleAsync(McpSessionKey rentingKey)
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, session) in _sessions)
        {
            if (key != rentingKey && session.Client is not null && now - session.LastUsed >= _idleTime
                && await session.Gate.WaitAsync(0).ConfigureAwait(false))
            {
                try
                {
                    await RetireAsync(key, session).ConfigureAwait(false);
                }
                finally
                {
                    session.Gate.Release();
                }
            }
        }
    }

    private async ValueTask EnforceLimitAsync(McpSessionKey rentingKey)
    {
        while (_sessions.Count > _maxSessions)
        {
            var oldest = _sessions
                .Where(pair => pair.Key != rentingKey && pair.Value.Client is not null && pair.Value.Gate.CurrentCount == 1)
                .OrderBy(pair => pair.Value.LastUsed)
                .Select(pair => (KeyValuePair<McpSessionKey, Session>?)pair)
                .FirstOrDefault();
            if (oldest is null || !await oldest.Value.Value.Gate.WaitAsync(0).ConfigureAwait(false))
            {
                // Every other session is busy; the limit yields until one is free rather than refusing a call.
                return;
            }

            try
            {
                await RetireAsync(oldest.Value.Key, oldest.Value.Value).ConfigureAwait(false);
            }
            finally
            {
                oldest.Value.Value.Gate.Release();
            }
        }
    }

    internal async ValueTask ReturnAsync(McpSessionKey key, Session session, bool faulted)
    {
        try
        {
            session.LastUsed = _clock.GetUtcNow();
            if (faulted || _disposed)
            {
                await RetireAsync(key, session).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async ValueTask RetireAsync(McpSessionKey key, Session session)
    {
        session.Retired = true;
        _sessions.TryRemove(new KeyValuePair<McpSessionKey, Session>(key, session));
        var client = session.Client;
        session.Client = null;
        if (client is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            client?.Dispose();
        }
    }

    /// <summary>Synchronous disposal, for hosts that dispose their service provider without awaiting.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var (key, session) in _sessions.ToArray())
        {
            // A client still in use is stopped too: the host is shutting down.
            await RetireAsync(key, session).ConfigureAwait(false);
        }
    }

    internal sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IMcpClient? Client { get; set; }

        public DateTimeOffset LastUsed { get; set; }

        public bool Retired { get; set; }
    }
}

/// <summary>A rented session. Dispose it to give the session back.</summary>
public sealed class McpSessionLease : IAsyncDisposable
{
    private readonly McpSessionPool _pool;
    private readonly McpSessionKey _key;
    private readonly McpSessionPool.Session _session;
    private bool _faulted;
    private int _returned;

    internal McpSessionLease(McpSessionPool pool, McpSessionKey key, McpSessionPool.Session session)
    {
        _pool = pool;
        _key = key;
        _session = session;
        Client = session.Client!;
    }

    /// <summary>The pooled client.</summary>
    public IMcpClient Client { get; }

    /// <summary>Says the call failed, so the session is disposed instead of reused.</summary>
    public void MarkFaulted() => _faulted = true;

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => Interlocked.Exchange(ref _returned, 1) == 0
            ? _pool.ReturnAsync(_key, _session, _faulted)
            : ValueTask.CompletedTask;
}
