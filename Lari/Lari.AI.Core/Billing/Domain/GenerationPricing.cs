namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Flat per-unit price for one generation operation (e.g. per image, per
/// video second, per TTS character) — declared per tenant/provider via
/// <c>ModuleParameterDefinition</c>, the same mechanism every other
/// module-level config value uses today. Distinct from <see cref="ModelPricing"/>,
/// which prices per-million-token chat/embedding usage.
/// </summary>
public sealed record GenerationPricing(
    string Operation,
    decimal UnitCost,
    string Currency = "USD");
