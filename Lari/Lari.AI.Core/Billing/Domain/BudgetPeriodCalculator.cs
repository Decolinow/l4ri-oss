namespace Lari.AI.Core.Billing.Domain;

using System.Globalization;

/// <summary>
/// Computes budget period start dates. Weekly
/// budgets start on ISO Monday (the previous behavior started on Sunday,
/// aligning with .NET's <c>DayOfWeek.Sunday == 0</c>).
/// </summary>
public static class BudgetPeriodCalculator
{
    /// <summary>
    /// Start of the period of <paramref name="period"/> that contains <paramref name="now"/>; <c>null</c> for <see cref="BudgetPeriod.Lifetime"/>.
    /// </summary>
    public static DateTimeOffset? GetPeriodStartDate(BudgetPeriod period, DateTimeOffset now)
    {
        return period switch
        {
            BudgetPeriod.Daily => new DateTimeOffset(now.Date, now.Offset),
            BudgetPeriod.Weekly => StartOfWeek(now),
            BudgetPeriod.Monthly => new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset),
            BudgetPeriod.Lifetime => null,
            _ => null
        };
    }

    /// <summary>
    /// Human-readable label for the current budget window, derived from the
    /// same period-start semantics as <see cref="GetPeriodStartDate"/> so the
    /// label always describes the window the spend was counted against.
    /// </summary>
    public static string GetPeriodLabel(BudgetPeriod period, DateTimeOffset now)
    {
        var culture = CultureInfo.InvariantCulture;
        return period switch
        {
            BudgetPeriod.Daily => $"Daily · {now.ToString("MMM d, yyyy", culture)}",
            BudgetPeriod.Weekly => $"Weekly · from {GetPeriodStartDate(period, now)?.ToString("MMM d", culture)}",
            BudgetPeriod.Monthly => $"Monthly · {now.ToString("MMMM yyyy", culture)}",
            _ => "Lifetime"
        };
    }

    private static DateTimeOffset StartOfWeek(DateTimeOffset now)
    {
        var daysSinceMonday = ((int)now.DayOfWeek + 6) % 7;
        return new DateTimeOffset(now.Date.AddDays(-daysSinceMonday), now.Offset);
    }
}
