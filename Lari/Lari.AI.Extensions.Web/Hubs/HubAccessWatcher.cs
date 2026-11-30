using System.Collections.Concurrent;
using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.SignalR;

namespace Lari.AI.Api.Hubs;

/// <summary>
/// Keeps what an open hub connection can do in line with what its user may do now. The hub already re-resolves access on every invocation,
/// so a change applies to the next call; this closes the gap of a connection that stays open and silent, and of a run subscription that
/// keeps streaming: when the access cache announces that a tenant's access changed (here or on another replica), each open connection of
/// that tenant is re-checked, and aborted when its user has no access any more (deactivated account or membership), and each run
/// subscription is re-checked, and ended when its user may no longer follow that run (the profiles were downgraded: only the owner of a run,
/// or a holder of <c>lari.runs.manage_all</c>, may follow it). A host without the access cache (<c>Mode=off</c>) never raises the event, so
/// while a run subscription exists the same re-check also runs on a timer (every <see cref="DefaultRecheckInterval"/>), which bounds how long
/// a downgrade can go unnoticed there. The work is bounded by the number of connections and subscriptions, with one resolution per user.
/// </summary>
public sealed class HubAccessWatcher : IDisposable
{
    /// <summary>How often the open run subscriptions are re-checked when nothing announces a change.</summary>
    public static readonly TimeSpan DefaultRecheckInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, HubCallerContext> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, RunSubscription> _subscriptions = new();
    private readonly IEffectiveAccessResolver? _resolver;
    private readonly IAccessChangeNotifier? _notifier;
    private readonly ILogger<HubAccessWatcher>? _logger;
    private readonly TimeSpan _interval;
    private readonly object _timerGate = new();
    private Timer? _timer;
    private int _rechecking;

    /// <summary>Creates the watcher and subscribes to the access change notifier, when there is one.</summary>
    /// <param name="resolver">Resolves the current effective access of a user; without it nothing is re-checked.</param>
    /// <param name="notifier">Raises an event when a tenant's access changes; the watcher unsubscribes on dispose.</param>
    /// <param name="logger">Optional logger for re-check failures.</param>
    /// <param name="recheckInterval">Period of the timer re-check while run subscriptions exist; defaults to <see cref="DefaultRecheckInterval"/>. A zero, negative or infinite value turns the timer off.</param>
    public HubAccessWatcher(
        IEffectiveAccessResolver? resolver = null,
        IAccessChangeNotifier? notifier = null,
        ILogger<HubAccessWatcher>? logger = null,
        TimeSpan? recheckInterval = null)
    {
        _resolver = resolver;
        _notifier = notifier;
        _logger = logger;
        _interval = recheckInterval ?? DefaultRecheckInterval;
        if (_notifier is not null)
        {
            _notifier.TenantAccessChanged += OnChanged;
        }
    }

    /// <summary>The number of open connections being watched.</summary>
    public int Connections => _connections.Count;

    /// <summary>The run subscriptions being followed.</summary>
    public int Subscriptions => _subscriptions.Count;

    /// <summary>Starts watching a connection; a repeated registration of the same connection id replaces the previous one.</summary>
    /// <param name="context">The caller context of the connection.</param>
    public void Register(HubCallerContext context) => _connections[context.ConnectionId] = context;

    /// <summary>Stops watching a connection and disposes the run subscriptions it owns.</summary>
    /// <param name="connectionId">The id of the connection that closed.</param>
    public void Unregister(string connectionId)
    {
        _connections.TryRemove(connectionId, out _);
        foreach (var pair in _subscriptions)
        {
            if (string.Equals(pair.Value.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                pair.Value.Dispose();
            }
        }
    }

    /// <summary>
    /// Starts watching a run subscription of <paramref name="context"/>'s user on a run owned by <paramref name="runOwnerUserId"/>. The
    /// returned ticket's <see cref="RunSubscription.Token"/> is cancelled when the connection ends or the user may no longer follow the
    /// run; dispose it when the subscription ends.
    /// </summary>
    public RunSubscription TrackRunSubscription(HubCallerContext context, string? runOwnerUserId)
    {
        ArgumentNullException.ThrowIfNull(context);
        var subscription = new RunSubscription(this, context, runOwnerUserId, context.ConnectionAborted);
        _subscriptions[subscription.Id] = subscription;
        EnsureTimer();
        return subscription;
    }

    /// <summary>
    /// Re-checks the open connections and run subscriptions of the tenant (all of them when the tenant is null); returns how many
    /// connections were closed. A subscription whose user lost access is ended with its connection; one whose user may no longer follow the
    /// run is ended alone.
    /// </summary>
    public async Task<int> RecheckAsync(string? tenantId)
    {
        if (_resolver is null)
        {
            return 0;
        }

        var closed = 0;
        var resolved = new Dictionary<(string Tenant, string User), EffectiveAccess?>();
        foreach (var context in _connections.Values)
        {
            var tenant = context.User?.FindFirstValue(LariClaimTypes.TenantId);
            var user = context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (tenant is null || user is null
                || (tenantId is not null && !string.Equals(tenant, tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                if (await ResolveOnceAsync(resolved, tenant, user) is null)
                {
                    context.Abort();
                    closed++;
                }
            }
            catch (Exception exception)
            {
                // The connection stays; the per-invocation check refuses what a user without access tries to do.
                _logger?.LogWarning(exception, "A hub connection could not be re-checked after an access change.");
            }
        }

        foreach (var subscription in _subscriptions.Values)
        {
            var tenant = subscription.Tenant;
            var user = subscription.UserId;
            if (tenant is null || user is null
                || (tenantId is not null && !string.Equals(tenant, tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                var access = await ResolveOnceAsync(resolved, tenant, user);
                if (access is null
                    || !(access.Holds(LariPermissions.RunsManageAll)
                        || (!string.IsNullOrWhiteSpace(subscription.RunOwnerUserId)
                            && string.Equals(subscription.RunOwnerUserId, user, StringComparison.Ordinal))))
                {
                    subscription.Revoke();
                }
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "A hub run subscription could not be re-checked after an access change.");
            }
        }

        return closed;
    }

    private async ValueTask<EffectiveAccess?> ResolveOnceAsync(
        Dictionary<(string Tenant, string User), EffectiveAccess?> resolved,
        string tenant,
        string user)
    {
        var key = (tenant.ToLowerInvariant(), user);
        if (!resolved.TryGetValue(key, out var access))
        {
            access = await _resolver!.ResolveAsync(tenant, user);
            resolved[key] = access;
        }

        return access;
    }

    private void OnChanged(string? tenantId)
    {
        if (!_connections.IsEmpty || !_subscriptions.IsEmpty)
        {
            _ = Task.Run(() => RecheckAsync(tenantId));
        }
    }

    private void EnsureTimer()
    {
        if (_resolver is null || _interval <= TimeSpan.Zero || _interval == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        lock (_timerGate)
        {
            _timer ??= new Timer(_ => Tick(), null, _interval, _interval);
        }
    }

    private void Tick()
    {
        if (_subscriptions.IsEmpty)
        {
            lock (_timerGate)
            {
                if (_subscriptions.IsEmpty)
                {
                    _timer?.Dispose();
                    _timer = null;
                }
            }

            return;
        }

        // One pass at a time: a slow resolver must not stack passes up.
        if (Interlocked.CompareExchange(ref _rechecking, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RecheckAsync(null);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "The periodic re-check of the hub run subscriptions failed.");
            }
            finally
            {
                Volatile.Write(ref _rechecking, 0);
            }
        });
    }

    /// <summary>Stops listening to the access change notifier and stops the re-check timer. Open connections and subscriptions are left as they are.</summary>
    public void Dispose()
    {
        if (_notifier is not null)
        {
            _notifier.TenantAccessChanged -= OnChanged;
        }

        lock (_timerGate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>One followed run: ends (its <see cref="Token"/> is cancelled) when the connection closes or the user may no longer follow the run.</summary>
    public sealed class RunSubscription : IDisposable
    {
        private readonly HubAccessWatcher _owner;
        private readonly CancellationTokenSource _source;
        private readonly CancellationToken _token;
        private int _revoked;

        internal RunSubscription(HubAccessWatcher owner, HubCallerContext context, string? runOwnerUserId, CancellationToken connectionAborted)
        {
            _owner = owner;
            _source = CancellationTokenSource.CreateLinkedTokenSource(connectionAborted);
            _token = _source.Token;
            ConnectionId = context.ConnectionId;
            Tenant = context.User?.FindFirstValue(LariClaimTypes.TenantId);
            UserId = context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            RunOwnerUserId = runOwnerUserId;
        }

        internal Guid Id { get; } = Guid.NewGuid();

        internal string ConnectionId { get; }

        internal string? Tenant { get; }

        internal string? UserId { get; }

        internal string? RunOwnerUserId { get; }

        /// <summary>Cancelled when the subscription must end.</summary>
        public CancellationToken Token => _token;

        /// <summary>True when the user lost the right to follow the run (as opposed to the connection simply closing).</summary>
        public bool Revoked => Volatile.Read(ref _revoked) == 1;

        internal void Revoke()
        {
            Interlocked.Exchange(ref _revoked, 1);
            try
            {
                _source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The subscription ended in the meantime.
            }
        }

        /// <summary>Ends the subscription: removes it from the watcher and releases its cancellation source (the token is not signalled by this call).</summary>
        public void Dispose()
        {
            _owner._subscriptions.TryRemove(Id, out _);
            _source.Dispose();
        }
    }
}
