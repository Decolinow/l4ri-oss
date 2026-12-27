using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Which run a conversation is busy with. A conversation takes one message at a time: a second run would read a history that the first
/// one is still writing.
/// </summary>
internal static class SessionActivity
{
    private const int MaxScan = 200;
    private const int Stripes = 64;

    /// <summary>
    /// A run that has shown no sign of life for this long (no heartbeat and no event) was lost with its process, and does not hold its
    /// conversation any more.
    /// </summary>
    internal static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(15);

    // The claim only covers "look for a run, then create one", so it expires soon after a replica that died holding it.
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClaimRetryDelay = TimeSpan.FromMilliseconds(50);

    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1))];

    private static readonly AgentRunState[] Working = [AgentRunState.Created, AgentRunState.Queued, AgentRunState.Running];

    /// <summary>
    /// Makes "look for a run, then create one" indivisible for a conversation: a semaphore in this process (the lock service of a single
    /// node does not exclude) and the host's <see cref="IDistributedLockService"/> across replicas. Disposing the result releases both.
    /// Null when the lock service did not grant the conversation in time; its own failure propagates.
    /// </summary>
    internal static async ValueTask<IAsyncDisposable?> ClaimAsync(
        IDistributedLockService? locks, string tenantId, Guid sessionId, CancellationToken cancellationToken)
    {
        var gate = Gates[(sessionId.GetHashCode() & int.MaxValue) % Stripes];
        await gate.WaitAsync(cancellationToken);
        var claimed = false;
        try
        {
            if (locks is null)
            {
                claimed = true;
                return new Claim(gate, null);
            }

            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var handle = await locks.AcquireLockAsync($"conversation-run:{tenantId}:{sessionId:N}", ClaimExpiry, cancellationToken);
                if (handle is not null)
                {
                    claimed = true;
                    return new Claim(gate, handle);
                }

                if (waited.Elapsed >= ClaimWait)
                {
                    return null;
                }

                await Task.Delay(ClaimRetryDelay, cancellationToken);
            }
        }
        finally
        {
            if (!claimed) gate.Release();
        }
    }

    private sealed class Claim(SemaphoreSlim gate, IDistributedLockHandle? handle) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (handle is not null) await handle.DisposeAsync();
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>The run of the conversation that is executing or about to, newest first; null when it is free.</summary>
    internal static async ValueTask<AgentRun?> FindWorkingRunAsync(
        IRunStore runs, IAgentRunEventStore events, string tenantId, string userId, string sessionId, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - SilentAfter;
        foreach (var state in Working)
        {
            foreach (var run in await runs.ListByStateAsync(tenantId, state, userId, MaxScan, 0, cancellationToken))
            {
                if (run.ParentRunId is not null || !string.Equals(run.SessionId, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (run.CreatedAt >= since || run.LastHeartbeatAt >= since
                    || (await events.GetByRunAsync(tenantId, run.Id, 0, cancellationToken)).Any(entry => entry.Timestamp >= since))
                {
                    return run;
                }
            }
        }

        return null;
    }

    /// <summary>The run of the conversation that waits for an approval; null when there is none.</summary>
    internal static async ValueTask<AgentRun?> FindRunAwaitingApprovalAsync(
        IRunStore runs, string tenantId, string userId, string sessionId, CancellationToken cancellationToken)
        => (await runs.ListByStateAsync(tenantId, AgentRunState.WaitingForApproval, userId, MaxScan, 0, cancellationToken))
            .FirstOrDefault(run => run.ParentRunId is null && string.Equals(run.SessionId, sessionId, StringComparison.Ordinal));
}
