namespace Lari.AI.Channels.Domain;

/// <summary>
/// A normalized outbound message to be delivered over a channel by an
/// <see cref="Lari.AI.Channels.Ports.IChannelOutboundSender"/>. A message
/// carries exactly one content kind: text (no attachments/template/buttons),
/// media (first attachment wins), an approved template
/// (<see cref="TemplateName"/>), or an interactive button list
/// (<see cref="InteractiveButtons"/>).
/// </summary>
public sealed record OutboundChannelMessage(
    string Channel,
    string ChannelAccountId,
    string ExternalConversationId,
    string Text,
    IReadOnlyCollection<ChannelAttachment>? Attachments = null,
    string? ReplyToExternalMessageId = null,
    string? TemplateName = null,
    string? TemplateLanguage = null,
    IReadOnlyCollection<string>? TemplateBodyParameters = null,
    IReadOnlyCollection<string>? TemplateHeaderParameters = null,
    IReadOnlyCollection<ChannelInteractiveButton>? InteractiveButtons = null,
    string? IdempotencyKey = null);
