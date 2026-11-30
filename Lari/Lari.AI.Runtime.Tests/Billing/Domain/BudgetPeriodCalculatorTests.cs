using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// weekly budgets must start on ISO Monday
/// (previously Sunday), with deterministic boundary tests.
/// </summary>
public sealed class BudgetPeriodCalculatorTests
{
    [Fact]
    public void Weekly_StartsOnThePreviousMonday()
    {
        // 2026-08-03 is a Monday; 2026-08-02 is the preceding Sunday.
        var monday = new DateTimeOffset(2026, 8, 3, 15, 0, 0, TimeSpan.Zero);
        var sunday = new DateTimeOffset(2026, 8, 2, 23, 59, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 8, 3, 0, 0, 0, TimeSpan.Zero),
            BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Weekly, monday));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 27, 0, 0, 0, TimeSpan.Zero),
            BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Weekly, sunday));
    }

    [Fact]
    public void Weekly_Midweek_StartsOnThatWeeksMonday()
    {
        var wednesday = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 8, 3, 0, 0, 0, TimeSpan.Zero),
            BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Weekly, wednesday));
    }

    [Fact]
    public void Daily_StartsAtMidnightOfTheSameDay()
    {
        var now = new DateTimeOffset(2026, 8, 5, 14, 30, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 8, 5, 0, 0, 0, TimeSpan.Zero),
            BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Daily, now));
    }

    [Fact]
    public void Monthly_StartsOnTheFirstOfTheMonth()
    {
        var now = new DateTimeOffset(2026, 8, 15, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero),
            BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Monthly, now));
    }

    [Fact]
    public void Lifetime_HasNoWindow()
    {
        Assert.Null(BudgetPeriodCalculator.GetPeriodStartDate(
            BudgetPeriod.Lifetime,
            new DateTimeOffset(2026, 8, 5, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Daily_Label_NamesTheSameDay()
    {
        var now = new DateTimeOffset(2026, 8, 5, 14, 30, 0, TimeSpan.Zero);

        Assert.Equal(
            "Daily · Aug 5, 2026",
            BudgetPeriodCalculator.GetPeriodLabel(BudgetPeriod.Daily, now));
    }

    [Fact]
    public void Weekly_Label_NamesTheWeekStartingMonday()
    {
        // 2026-08-05 is a Wednesday; its week starts Monday 2026-08-03.
        var now = new DateTimeOffset(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            "Weekly · from Aug 3",
            BudgetPeriodCalculator.GetPeriodLabel(BudgetPeriod.Weekly, now));
    }

    [Fact]
    public void Monthly_Label_NamesTheCurrentMonth()
    {
        var now = new DateTimeOffset(2026, 8, 15, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            "Monthly · August 2026",
            BudgetPeriodCalculator.GetPeriodLabel(BudgetPeriod.Monthly, now));
    }

    [Fact]
    public void Lifetime_Label_IsLifetime()
    {
        Assert.Equal(
            "Lifetime",
            BudgetPeriodCalculator.GetPeriodLabel(
                BudgetPeriod.Lifetime,
                new DateTimeOffset(2026, 8, 5, 0, 0, 0, TimeSpan.Zero)));
    }
}
