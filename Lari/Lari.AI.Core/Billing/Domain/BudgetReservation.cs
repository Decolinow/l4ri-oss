namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Tokens held against the token budgets that apply to one model call, from before the call is made until it
/// ends. Usage is recorded separately, once the call has produced it. <see cref="Tokens"/> is the amount the hold
/// took (for an up-to reservation, the granted amount); <see cref="ExpiresAt"/> is when the hold lapses by itself.
/// </summary>
public sealed record BudgetReservation(
    Guid Id,
    string TenantId,
    string? UserId,
    string? AgentId,
    long Tokens,
    DateTimeOffset? ExpiresAt = null);
