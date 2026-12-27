using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Runtime.Conversations.Publishing;

/// <summary>
/// Process-local record of the newest progress report of each running job, per session. A client that opens the conversation while a job runs
/// asks it for the current state; the publisher fills it. Progress is ephemeral: nothing here is stored in the conversation or survives a
/// restart. With several replicas each keeps its own view, unless an <see cref="ISessionProgressStore"/> is registered (the Redis one is added
/// by <c>AddLariRedisDistribution</c>): the async methods then also write to it and read from it, so a client that reconnects to another
/// replica sees the jobs of every replica. The methods without <c>Async</c> only look at this process.
/// </summary>
/// <remarks>
/// An entry ends <see cref="IdleLifetime"/> after its last report; a report in a terminal state ends <see cref="TerminalLifetime"/> after it, so a
/// client that reconnects still sees the failure. At most <see cref="MaxJobsPerSession"/> jobs per session and <see cref="MaxEntries"/> overall
/// are kept; the oldest are dropped first.
/// </remarks>
public sealed class SessionProgressTracker
{
    /// <summary>How long a running job's last report is kept without a newer one.</summary>
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(30);

    /// <summary>How long the report of a job that ended is kept.</summary>
    public static readonly TimeSpan TerminalLifetime = TimeSpan.FromMinutes(2);

    /// <summary>The most jobs kept for one session.</summary>
    public const int MaxJobsPerSession = 20;

    /// <summary>The most entries kept in all.</summary>
    public const int MaxEntries = 5_000;

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<(string Tenant, Guid Session, string Job), Entry> _entries = new();
    private long _lastRevision;

    /// <summary>Creates the tracker.</summary>
    /// <param name="clock">The clock; defaults to the system clock.</param>
    /// <param name="shared">The shared copy, or <see langword="null"/> to keep progress in this process only.</param>
    /// <param name="logger">Receives a warning when the shared copy cannot be reached; the progress then stays in this process.</param>
    public SessionProgressTracker(TimeProvider? clock = null, ISessionProgressStore? shared = null, ILogger<SessionProgressTracker>? logger = null)
    {
        _clock = clock ?? TimeProvider.System;
        _shared = shared;
        _logger = logger ?? NullLogger<SessionProgressTracker>.Instance;
    }

    private readonly ISessionProgressStore? _shared;
    private readonly ILogger _logger;

    /// <summary>Records a report like <see cref="Set"/> and also writes it to the shared store, when there is one.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="progress">The report.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async ValueTask<MediaJobProgressUpdate> SetAsync(
        string tenantId, Guid sessionId, MediaJobProgress progress, CancellationToken cancellationToken = default)
    {
        var update = Set(tenantId, sessionId, progress);
        if (_shared is not null)
        {
            var lifetime = MediaJobStates.IsTerminal(progress.State) ? TerminalLifetime : IdleLifetime;
            await GuardAsync(
                () => _shared.SetAsync(tenantId, sessionId, update, update.At + lifetime, cancellationToken).AsTask(), cancellationToken);
        }

        return update;
    }

    /// <summary>The reports of this process and of the shared store together; for a job both have, the newer revision wins. Oldest first.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async ValueTask<IReadOnlyList<MediaJobProgressUpdate>> SnapshotAsync(
        string tenantId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        var local = Snapshot(tenantId, sessionId);
        if (_shared is null)
        {
            return local;
        }

        IReadOnlyList<MediaJobProgressUpdate> remote = [];
        await GuardAsync(async () => remote = await _shared.ListAsync(tenantId, sessionId, cancellationToken), cancellationToken);
        return local.Concat(remote)
            .GroupBy(update => update.Progress.JobId)
            .Select(group => group.MaxBy(update => update.Revision)!)
            .OrderBy(update => update.Revision)
            .TakeLast(MaxJobsPerSession)
            .ToArray();
    }

    /// <summary>Drops a job like <see cref="Remove"/> and also from the shared store, when there is one.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="jobId">The job.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async ValueTask RemoveAsync(string tenantId, Guid sessionId, string jobId, CancellationToken cancellationToken = default)
    {
        Remove(tenantId, sessionId, jobId);
        if (_shared is not null)
        {
            await GuardAsync(() => _shared.RemoveAsync(tenantId, sessionId, jobId, cancellationToken).AsTask(), cancellationToken);
        }
    }

    // Progress is a convenience: a shared store that does not answer never stops a job or a client.
    private async Task GuardAsync(Func<Task> call, CancellationToken cancellationToken)
    {
        try
        {
            await call();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "The shared job progress could not be reached; this process keeps its own view.");
        }
    }


    /// <summary>
    /// Records a report and returns it with its revision. Revisions are strictly increasing across the tracker (they start from the clock, so a
    /// restart does not go back), which is stronger than the per-job order a client needs.
    /// </summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="progress">The report.</param>
    public MediaJobProgressUpdate Set(string tenantId, Guid sessionId, MediaJobProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            Prune(now);
            _lastRevision = Math.Max(_lastRevision + 1, now.ToUnixTimeMilliseconds());
            var update = new MediaJobProgressUpdate(progress, _lastRevision, now);
            var lifetime = MediaJobStates.IsTerminal(progress.State) ? TerminalLifetime : IdleLifetime;
            _entries[(tenantId, sessionId, progress.JobId)] = new Entry(update, now + lifetime);
            Trim(tenantId, sessionId);
            return update;
        }
    }

    /// <summary>The newest report of each job of the session that has not ended its lifetime, oldest first.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    public IReadOnlyList<MediaJobProgressUpdate> Snapshot(string tenantId, Guid sessionId)
    {
        lock (_gate)
        {
            Prune(_clock.GetUtcNow());
            return _entries
                .Where(pair => pair.Key.Tenant == tenantId && pair.Key.Session == sessionId)
                .Select(pair => pair.Value.Update)
                .OrderBy(update => update.Revision)
                .ToArray();
        }
    }

    /// <summary>Drops what the conversation no longer needs, such as a job whose result message was delivered.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="jobId">The job.</param>
    public void Remove(string tenantId, Guid sessionId, string jobId)
    {
        lock (_gate)
        {
            _entries.Remove((tenantId, sessionId, jobId));
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
        {
            _entries.Remove(key);
        }
    }

    private void Trim(string tenantId, Guid sessionId)
    {
        var ofSession = _entries.Where(pair => pair.Key.Tenant == tenantId && pair.Key.Session == sessionId).ToArray();
        if (ofSession.Length > MaxJobsPerSession)
        {
            foreach (var pair in ofSession.OrderBy(pair => pair.Value.Update.Revision).Take(ofSession.Length - MaxJobsPerSession))
            {
                _entries.Remove(pair.Key);
            }
        }

        if (_entries.Count > MaxEntries)
        {
            foreach (var pair in _entries.OrderBy(pair => pair.Value.Update.Revision).Take(_entries.Count - MaxEntries).ToArray())
            {
                _entries.Remove(pair.Key);
            }
        }
    }

    private sealed record Entry(MediaJobProgressUpdate Update, DateTimeOffset ExpiresAt);
}
