using System.Collections.Concurrent;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// Remembers which messaging channel started a run, for records that say where a request came from. It is kept in the
/// process and bounded: a run marked long ago, or on another node, reads as unknown, so it must never decide access.
/// </summary>
public sealed class RunChannelMarks
{
    private const int Capacity = 4096;
    private readonly ConcurrentDictionary<Guid, string> _channels = new();
    private readonly ConcurrentQueue<Guid> _order = new();

    /// <summary>Marks the root run as started by <paramref name="channel"/> (for example <c>whatsapp</c>).</summary>
    public void Mark(Guid rootRunId, string channel)
    {
        if (!_channels.TryAdd(rootRunId, channel))
        {
            return;
        }

        _order.Enqueue(rootRunId);
        while (_order.Count > Capacity && _order.TryDequeue(out var oldest))
        {
            _channels.TryRemove(oldest, out _);
        }
    }

    /// <summary>The channel of the root run, or null when none was marked.</summary>
    public string? Find(Guid rootRunId) => _channels.GetValueOrDefault(rootRunId);

    private readonly ConcurrentDictionary<Guid, string> _policyChannels = new();
    private readonly ConcurrentQueue<Guid> _policyOrder = new();

    /// <summary>
    /// Records the channel of any run, child runs included, in the values of <c>AgentChannels</c>, so that rules limited to a channel
    /// apply to it. It does not change what <see cref="Find"/> answers. Nothing is recorded for a null channel.
    /// </summary>
    public void Carry(Guid runId, string? channel)
    {
        if (channel is null || !_policyChannels.TryAdd(runId, channel))
        {
            return;
        }

        _policyOrder.Enqueue(runId);
        while (_policyOrder.Count > Capacity && _policyOrder.TryDequeue(out var oldest))
        {
            _policyChannels.TryRemove(oldest, out _);
        }
    }

    /// <summary>The channel carried for the run, or null when none was.</summary>
    public string? ChannelOf(Guid runId) => _policyChannels.GetValueOrDefault(runId);
}
