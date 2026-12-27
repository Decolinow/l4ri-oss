namespace Lari.AI.Channels.Domain;

/// <summary>
/// Delivery status update for an outbound message received from the
/// transport (WhatsApp status webhook). States are monotonic.
/// </summary>
/// <remarks>
/// <see cref="ErrorDescription"/> is the text of the first entry of <see cref="Errors"/>. The pricing values are the transport's own
/// words (WhatsApp <c>pricing.pricing_model</c> and <c>pricing.category</c>) and are null when it sent none.
/// </remarks>
public sealed record ChannelStatusUpdate(
    string ExternalMessageId,
    ChannelMessageStatus Status,
    DateTimeOffset OccurredAt,
    string? ErrorDescription = null,
    IReadOnlyList<ChannelStatusError>? Errors = null,
    string? PricingModel = null,
    string? PricingCategory = null,
    bool? Billable = null);

/// <summary>One error a transport reported with a delivery status.</summary>
public sealed record ChannelStatusError(
    int? Code,
    string? Title,
    string? Message = null,
    string? Details = null);
