using System.Collections.Concurrent;

namespace Lari.AI.Channels.Application;

/// <summary>What <see cref="ChannelRateLimiter"/> says about one inbound message.</summary>
public enum ChannelRateDecision
{
    /// <summary>Within the limits.</summary>
    Allowed,
    /// <summary>The first message over a limit; the sender may be told once.</summary>
    FirstRefused,
    /// <summary>Over a limit, and the sender was already told.</summary>
    Refused
}

/// <summary>
/// Messages per sender over the last minute and the last 24 hours. Process-local: each replica counts on its own, and a restart
/// starts over.
/// </summary>
public sealed class ChannelRateLimiter(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Sender> _senders = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, (int PerMinute, int PerDay)> _limits = new(StringComparer.Ordinal);

    /// <summary>Limits of one group, which win over the caller's for senders named <c>group|...</c>.</summary>
    public void SetLimits(string group, int perMinute, int perDay) => _limits[group] = (perMinute, perDay);

    /// <summary>
    /// Counts the message of <paramref name="sender"/> when it fits; a refused one is not counted. A message counted before (a retry
    /// of the same delivery) stays allowed. A limit of zero or less is no limit. <paramref name="sentAt"/> is when the message was
    /// sent: a burst that is processed slowly is still one burst.
    /// </summary>
    public ChannelRateDecision Register(string sender, string messageId, int perMinute, int perDay, DateTimeOffset? sentAt = null)
    {
        var clock = _clock.GetUtcNow();
        var now = sentAt is { } sent && sent < clock ? sent : clock;
        var separator = sender.IndexOf('|', StringComparison.Ordinal);
        if (separator > 0 && _limits.TryGetValue(sender[..separator], out var limits))
        {
            (perMinute, perDay) = limits;
        }

        lock (_gate)
        {
            if (!_senders.TryGetValue(sender, out var state))
            {
                _senders[sender] = state = new Sender();
            }

            while (state.Accepted.TryPeek(out var oldest) && now - oldest.At >= TimeSpan.FromDays(1))
            {
                state.Accepted.Dequeue();
            }

            if (state.Accepted.Any(entry => entry.MessageId == messageId))
            {
                return ChannelRateDecision.Allowed;
            }

            var overMinute = perMinute > 0 && state.Accepted.Count(entry => now - entry.At < TimeSpan.FromMinutes(1)) >= perMinute;
            var overDay = perDay > 0 && state.Accepted.Count >= perDay;
            if (overMinute || overDay)
            {
                var told = state.Told;
                state.Told = true;
                return told ? ChannelRateDecision.Refused : ChannelRateDecision.FirstRefused;
            }

            state.Told = false;
            state.Accepted.Enqueue((now, messageId));
            return ChannelRateDecision.Allowed;
        }
    }

    private sealed class Sender
    {
        public Queue<(DateTimeOffset At, string MessageId)> Accepted { get; } = new();
        public bool Told { get; set; }
    }
}
