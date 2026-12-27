using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class UsagePromptCacheRateTests
{
    [Fact]
    public void AnAgentReportsThePromptTokensItsCacheReadsAreAShareOf()
    {
        var accumulator = new UsageReportAccumulator();
        accumulator.Add(new UsageRollupRow(
            "t", new DateOnly(2026, 3, 1), UsageRollupKind.Ledger, "u", "agent", "p", "m",
            (int)EmbeddingUsagePurpose.ChatCompletion, "lari", "", "USD",
            new UsageMeasures(Calls: 1, Tokens: 150, InputTokens: 100, OutputTokens: 50, CacheReadTokens: 300, CacheWriteTokens: 100)));

        var report = accumulator.Build(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, 0, 1);

        var agent = Assert.Single(report.ByAgent);
        Assert.Equal(300, agent.CacheReadTokens);
        Assert.Equal(500, agent.PromptTokens);
    }
}
