using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>The report window is a query parameter: the last day of the calendar must not turn the day loop into an exception.</summary>
public sealed class UsageAnalyticsExtremeWindowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("0001-01-01T00:00:00Z", "9999-12-31T23:59:59Z")]
    [InlineData("2026-01-01T00:00:00Z", "9999-12-31T23:59:59Z")]
    public async Task AWindowThatEndsOnTheLastDayOfTheCalendarIsAnswered(string since, string until)
    {
        var service = new UsageAnalyticsService(new InMemoryChatStore(), new InMemoryEmbeddingUsageStore(), new InMemoryGenerationUsageStore());

        var report = await service.GetReportAsync("t", DateTimeOffset.Parse(since), DateTimeOffset.Parse(until), Ct);

        Assert.NotNull(report);
    }
}
