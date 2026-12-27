using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>Process-local <see cref="IChannelUnknownSenderCounter"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryChannelUnknownSenderCounter : IChannelUnknownSenderCounter
{
    private readonly Dictionary<(string Tenant, string Channel), ChannelUnknownSenders> _counts = [];
    private readonly Lock _gate = new();

    /// <inheritdoc />
    public ValueTask AddAsync(string tenantId, string channel, long messages, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var current = _counts.GetValueOrDefault((tenantId, channel));
            _counts[(tenantId, channel)] = new ChannelUnknownSenders(
                (current?.Messages ?? 0) + messages, current?.LastAt > at ? current.LastAt : at);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<ChannelUnknownSenders> GetAsync(string tenantId, string channel, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_counts.GetValueOrDefault((tenantId, channel)) ?? new ChannelUnknownSenders(0, null));
        }
    }
}
