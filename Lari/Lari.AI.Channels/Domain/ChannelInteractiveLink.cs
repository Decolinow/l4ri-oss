namespace Lari.AI.Channels.Domain;

/// <summary>A button that opens a web address (WhatsApp "cta_url"). Tapping it sends nothing back.</summary>
public sealed record ChannelInteractiveLink(
    string Title,
    string Url);
