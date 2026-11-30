namespace Lari.AI.Channels.Domain;

/// <summary>
/// One reply button of an interactive outbound message. Transport adapters
/// map this onto their native interactive payload (e.g. WhatsApp "reply"
/// buttons). <see cref="Id"/> is the machine-readable value echoed back when
/// the recipient taps the button.
/// </summary>
public sealed record ChannelInteractiveButton(
    string Id,
    string Title);
