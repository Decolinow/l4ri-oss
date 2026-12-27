namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The calendar of the spend caps: a day turns over at midnight of America/Sao_Paulo, a week on its Monday and a month on its first.
/// Every start is returned in UTC.
/// </summary>
public static class SpendCalendar
{
    /// <summary>The IANA id of the zone the spend caps are counted in.</summary>
    public const string ZoneId = "America/Sao_Paulo";

    /// <summary>The zone of <see cref="ZoneId"/>; a fixed UTC-3 (Brazil has no daylight saving) on a host without time zone data.</summary>
    public static TimeZoneInfo Zone { get; } = Find();

    /// <summary>The start of the cap day that contains <paramref name="now"/>.</summary>
    public static DateTimeOffset DayStart(DateTimeOffset now) => BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Daily, now, Zone)!.Value;

    /// <summary>The start of the cap week (Monday) that contains <paramref name="now"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now) => BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Weekly, now, Zone)!.Value;

    /// <summary>The start of the cap month that contains <paramref name="now"/>.</summary>
    public static DateTimeOffset MonthStart(DateTimeOffset now) => BudgetPeriodCalculator.GetPeriodStartDate(BudgetPeriod.Monthly, now, Zone)!.Value;

    /// <summary>The cap day an instant belongs to.</summary>
    public static DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Zone).DateTime);

    /// <summary>The first instant of a cap day.</summary>
    public static DateTimeOffset StartOf(DateOnly day) => DayStart(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero));

    private static TimeZoneInfo Find()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(ZoneId);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.CreateCustomTimeZone(ZoneId, TimeSpan.FromHours(-3), ZoneId, ZoneId);
        }
    }
}
