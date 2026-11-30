using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>
/// Writes the security audit entry of a change that is already committed. The entry must never turn the committed change into a
/// <c>500</c>: the write is retried, and when it still fails the failure is counted (<c>lari.security.audit.write_failures</c>) and logged
/// at error level with the whole entry, so an operator has a trail to restore. Cancellation of the request is not honoured here on
/// purpose: the change happened, so its record is written even when the client went away.
/// </summary>
public static class SecurityAuditWriter
{
    private const int Attempts = 3;

    /// <summary>Records the entry (retries start after <paramref name="retryDelay"/>, 25 ms by default, and double); returns false (after logging) when every attempt failed. Never throws for a store failure.</summary>
    public static async ValueTask<bool> RecordAfterCommitAsync(ISecurityAuditStore store, SecurityAuditEntry entry, ILogger? logger = null, TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entry);
        var delay = retryDelay ?? TimeSpan.FromMilliseconds(25);
        Exception? last = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            try
            {
                await store.RecordAsync(entry, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (Exception exception)
            {
                last = exception;
                if (attempt < Attempts - 1 && delay > TimeSpan.Zero)
                {
                    await Task.Delay(TimeSpan.FromTicks(delay.Ticks << attempt)).ConfigureAwait(false);
                }
            }
        }

        LariDiagnostics.SecurityAuditWriteFailuresCounter.Add(1);
        logger?.LogError(
            last,
            "The security audit entry {EntryId} ({Action}) of tenant {TenantId} could not be written after {Attempts} attempts, although the change it records was committed. Actor {ActorUserId}, subject {Identifier}, detail {Detail}, at {OccurredAt}.",
            entry.Id,
            entry.Action,
            entry.TenantId,
            Attempts,
            entry.UserId,
            entry.Identifier,
            entry.Detail,
            entry.Timestamp);
        return false;
    }
}
