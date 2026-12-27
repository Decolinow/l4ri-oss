using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Domain;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Monotonic delivery-status state machine. The success
/// chain <c>Accepted &lt; Sent &lt; Delivered &lt; Read</c> never downgrades:
/// a late or out-of-order confirmation is ignored. <c>Failed</c> applies only
/// to a message the transport has not yet confirmed as sent; a confirmed
/// success is never downgraded by a conflicting failure report.
/// </summary>
public static class OutboxStatusTransition
{
    private static int Rank(OutboxEntryStatus status) => status switch
    {
        OutboxEntryStatus.Accepted => 1,
        OutboxEntryStatus.Sent => 2,
        OutboxEntryStatus.Delivered => 3,
        OutboxEntryStatus.Read => 4,
        _ => 0,
    };

    /// <summary>
    /// True when <paramref name="entry"/> may be handed to the sender at <paramref name="now"/>: a <c>Pending</c> entry whose hold has
    /// passed, or a <c>Failed</c> entry that has a retry time which has passed. A <c>Failed</c> entry <b>without</b> a retry time is a failure
    /// a status webhook reported for a message the transport had accepted; it is terminal (the doc says so) and is never sent again,
    /// because the first copy may still reach the recipient.
    /// </summary>
    /// <param name="entry">The entry to test.</param>
    /// <param name="now">The current time.</param>
    public static bool IsDue(ChannelOutboxEntry entry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Status switch
        {
            OutboxEntryStatus.Pending => entry.NextAttemptAt is null || entry.NextAttemptAt <= now,
            OutboxEntryStatus.Failed => entry.NextAttemptAt is { } retryAt && retryAt <= now,
            _ => false,
        };
    }

    /// <summary>Computes the next outbox status after a delivery-status report from the transport.</summary>
    /// <param name="current">The entry's current status.</param>
    /// <param name="incoming">The status the transport reported.</param>
    /// <param name="next">The resulting status; equals <paramref name="current"/> when the report is ignored.</param>
    /// <returns><c>true</c> when the report changes the status; <c>false</c> when it is ignored (entry still <c>Pending</c> or <c>Sending</c>, already terminal, a failure report on an entry beyond <c>Accepted</c>, or no forward move in the success chain).</returns>
    public static bool TryApply(
        OutboxEntryStatus current,
        ChannelMessageStatus incoming,
        out OutboxEntryStatus next)
    {
        next = current;

        if (current is OutboxEntryStatus.Failed or OutboxEntryStatus.DeadLetter)
        {
            return false; // terminal
        }

        if (current is OutboxEntryStatus.Pending or OutboxEntryStatus.Sending)
        {
            return false; // not yet accepted by the transport — nothing to correlate
        }

        if (incoming == ChannelMessageStatus.Failed)
        {
            if (current == OutboxEntryStatus.Accepted)
            {
                next = OutboxEntryStatus.Failed;
                return true;
            }

            return false; // never downgrade a confirmed success
        }

        var incomingNext = incoming switch
        {
            ChannelMessageStatus.Sent => OutboxEntryStatus.Sent,
            ChannelMessageStatus.Delivered => OutboxEntryStatus.Delivered,
            ChannelMessageStatus.Read or ChannelMessageStatus.Played => OutboxEntryStatus.Read,
            _ => OutboxEntryStatus.Pending,
        };

        if (Rank(incomingNext) > Rank(current))
        {
            next = incomingNext;
            return true;
        }

        return false;
    }
}
