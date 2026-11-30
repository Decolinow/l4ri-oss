namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// A spending or token budget for a scope and period.
/// </summary>
/// <remarks>
/// <see cref="Limit"/> is a literal cap, not a sentinel. A budget with <c>Limit</c> 0 and
/// <c>IsUnlimited</c> false is a zero-limit budget that blocks all spend. Set <c>IsUnlimited</c> to true
/// to express "no cap"; that flag, not a zero or large <c>Limit</c>, is the only way to mean unlimited.
/// </remarks>
/// <param name="IsUnlimited">When true the budget never reports exceeded and <c>Limit</c> is ignored. Defaults to false.</param>
public sealed record LariBudget(
    Guid Id,
    string? TenantId = null,
    string? UserId = null,
    BudgetLimitType LimitType = BudgetLimitType.Currency,
    decimal Limit = 0,
    BudgetPeriod Period = BudgetPeriod.Monthly,
    decimal AlertThreshold = 0.8m,
    bool IsActive = true,
    string Currency = "USD",
    string? AgentId = null,
    int? MaxTokensPerConversation = null,
    int? MaxTokensPerEmbedding = null,
    int? MaxTokensTotal = null,
    bool IsUnlimited = false)
{
    /// <summary>
    /// The total budget for the period. For token budgets
    /// <see cref="MaxTokensTotal"/> overrides the legacy <see cref="Limit"/>.
    /// </summary>
    public decimal EffectiveTotalLimit =>
        LimitType == BudgetLimitType.Tokens ? (MaxTokensTotal ?? Limit) : Limit;

    /// <summary>
    /// True when <paramref name="usage"/> has reached the effective limit. Always false for an unlimited budget;
    /// a zero-limit budget (not unlimited) is exceeded by any usage, including zero.
    /// </summary>
    public bool IsLimitExceeded(decimal usage) => !IsUnlimited && usage >= EffectiveTotalLimit;
}
