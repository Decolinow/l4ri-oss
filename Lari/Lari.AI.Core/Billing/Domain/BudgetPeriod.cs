namespace Lari.AI.Core.Billing.Domain;

/// <summary>The window over which a budget accumulates usage.</summary>
public enum BudgetPeriod
{
    /// <summary>Resets every day.</summary>
    Daily,
    /// <summary>Resets every week.</summary>
    Weekly,
    /// <summary>Resets every month.</summary>
    Monthly,
    /// <summary>Never resets: counts all usage since the budget was created.</summary>
    Lifetime
}
