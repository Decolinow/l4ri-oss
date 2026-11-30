namespace Lari.AI.Channels.Domain;

/// <summary>
/// Decision produced by an <see cref="Lari.AI.Channels.Ports.IChannelPricingPolicy"/>.
/// Pricing rules change over time (Meta price-milestone changes) so they are
/// never hardcoded in adapters — this abstraction keeps them injectable.
/// </summary>
public sealed record MessagePricingDecision(
    decimal EstimatedCost,
    string Currency,
    string Reason);
