namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// A hold of projected generation cost against the currency budgets that apply to the caller. <see cref="Cost"/> is the amount the
/// hold took (for an up-to reservation, the granted amount); <see cref="ExpiresAt"/> is when the hold lapses by itself.
/// </summary>
public sealed record GenerationBudgetReservation(
    Guid Id,
    string TenantId,
    string? UserId,
    string? AgentId,
    decimal Cost,
    string Currency,
    DateTimeOffset? ExpiresAt = null);
