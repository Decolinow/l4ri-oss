using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Domain;

public sealed class BudgetPeriodInZoneTests
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    // 2026-12-15 02:00 UTC is still the evening of Monday 14 December in Sao Paulo (UTC-3).
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ADailyPeriodStartsAtLocalMidnight()
        => Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero), BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Daily, Now, SaoPaulo));

    [Fact]
    public void AWeeklyPeriodStartsOnTheLocalMondayAndAMonthlyOneOnTheLocalFirst()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero), BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Weekly, Now, SaoPaulo));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero), BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Monthly, Now, SaoPaulo));
        // The first instant of a month in the zone belongs to the previous month in UTC.
        var firstMoment = new DateTimeOffset(2027, 1, 1, 2, 30, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero), BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Monthly, firstMoment, SaoPaulo));
    }

    [Fact]
    public void UtcMatchesTheInstantOverloadAndLifetimeHasNoStart()
    {
        foreach (var period in new[] { BudgetPeriod.Daily, BudgetPeriod.Weekly, BudgetPeriod.Monthly })
        {
            Assert.Equal(
                BudgetPeriodCalculator.GetPeriodStartDate(period, Now),
                BudgetPeriodCalculator.GetPeriodStartDate(period, Now, TimeZoneInfo.Utc));
        }

        Assert.Null(BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Lifetime, Now, SaoPaulo));
    }
}
