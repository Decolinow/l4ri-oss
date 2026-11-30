using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// A channel-specific outbound adapter. The host composes all enabled
/// adapters behind the provider-agnostic <see cref="IChannelOutboundSender"/>
/// port so multiple channels can be enabled together.
/// </summary>
public interface IChannelOutboundAdapter : IChannelOutboundSender
{
    /// <summary>Lower-case channel names (for example <c>whatsapp</c>) this adapter can send for.</summary>
    IReadOnlySet<string> SupportedChannels { get; }
}
