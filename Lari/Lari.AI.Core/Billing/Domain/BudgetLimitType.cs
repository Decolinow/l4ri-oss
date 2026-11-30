namespace Lari.AI.Core.Billing.Domain;

/// <summary>What a budget limit is expressed in.</summary>
public enum BudgetLimitType
{
    /// <summary>A money amount in the budget's currency.</summary>
    Currency,
    /// <summary>A number of tokens.</summary>
    Tokens
}
