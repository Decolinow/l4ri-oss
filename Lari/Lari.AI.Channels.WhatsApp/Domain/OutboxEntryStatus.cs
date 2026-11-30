namespace Lari.AI.Channels.WhatsApp.Domain;

/// <summary>
/// Lifecycle states of a <see cref="ChannelOutboxEntry"/>, matching the
/// recommended internal states of the channel contract. The success chain is
/// monotonic — <c>Accepted &lt; Sent &lt; Delivered &lt; Read</c> — so a late or
/// out-of-order confirmation never downgrades a message; <c>Failed</c> and
/// <c>DeadLetter</c> are terminal.
/// </summary>
public enum OutboxEntryStatus
{
    /// <summary>Queued or held, not yet claimed for a send attempt.</summary>
    Pending,
    /// <summary>Claimed by the dispatcher; a send attempt is in progress.</summary>
    Sending,
    /// <summary>The transport accepted the message and returned a message id; delivery is not yet confirmed.</summary>
    Accepted,
    /// <summary>A status webhook confirmed the message was sent.</summary>
    Sent,
    /// <summary>A status webhook confirmed delivery to the recipient.</summary>
    Delivered,
    /// <summary>A status webhook reported that the recipient read the message.</summary>
    Read,
    /// <summary>A send attempt failed and is retried after its backoff (the entry has a retry time), or a status webhook reported a failure for an accepted message (no retry time: terminal, never sent again).</summary>
    Failed,
    /// <summary>Terminal: attempts exhausted or a failure that must not be re-sent; needs operator review.</summary>
    DeadLetter,
}
