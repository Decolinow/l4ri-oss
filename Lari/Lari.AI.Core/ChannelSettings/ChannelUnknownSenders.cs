namespace Lari.AI.Core.ChannelSettings;

/// <summary>Messages a channel ignored because nobody linked their sender. Only counts: no number and no text is kept.</summary>
/// <param name="Messages">Messages ignored since the count began.</param>
/// <param name="LastAt">When the latest one was ignored; null when none was.</param>
public sealed record ChannelUnknownSenders(long Messages, DateTimeOffset? LastAt);

/// <summary>Keeps the count of ignored messages of each tenant and channel.</summary>
public interface IChannelUnknownSenderCounter
{
    /// <summary>Adds <paramref name="messages"/> to the count, atomically.</summary>
    ValueTask AddAsync(string tenantId, string channel, long messages, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>The count of the tenant and channel; zero when nothing was ignored.</summary>
    ValueTask<ChannelUnknownSenders> GetAsync(string tenantId, string channel, CancellationToken cancellationToken = default);
}
