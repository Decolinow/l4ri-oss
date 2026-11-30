using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The behaviour differences of the ledger-based report against the old session-based one are named and pinned: a CLI row groups under
/// the route provider, a row groups under the executing user and agent, usage lands on the day of the call, a deleted session's
/// usage stays, a child's cost is part of the parent session, and a call without usage shows as unavailable.
/// </summary>
public sealed class UsageAnalyticsNamedDifferencesTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(2026, 3, 20, 15, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Chat(
        DateTimeOffset at, int tokens, decimal? cost, string? user = "u1", string? agent = null, string provider = "anthropic",
        string model = "claude-x", string? executor = "lari", string? session = null, string? rootRun = null, bool unavailable = false)
        => new(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, user, session, null, agent, provider, model, cost, "USD", at,
            InputTokens: tokens, OutputTokens: 0, UsageUnavailable: unavailable, Executor: executor, RootRunId: rootRun);

    private static async Task<UsageAnalyticsReport> ReportAsync(IEnumerable<EmbeddingUsageRecord> ledger, IEnumerable<ChatSession>? sessions = null)
    {
        var ledgerStore = new InMemoryEmbeddingUsageStore();
        foreach (var row in ledger) await ledgerStore.RecordAsync(row, Ct);
        var sessionStore = new InMemoryChatStore();
        foreach (var session in sessions ?? []) await sessionStore.UpsertAsync(session, cancellationToken: Ct);
        return await new UsageAnalyticsService(sessionStore, ledgerStore).GetReportAsync(Tenant, Now.AddDays(-10), Now, Ct);
    }

    [Fact]
    public async Task ACliRowGroupsUnderTheRouteProviderAndTheExecutionKindIsTheExecutor()
    {
        var report = await ReportAsync(
        [
            Chat(Now.AddHours(-3), 100, 0.4m, executor: "claude-code", provider: "anthropic"),
            Chat(Now.AddHours(-2), 50, 0.1m, executor: "codex", provider: "openai", model: "gpt-x"),
            Chat(Now.AddHours(-1), 10, 0.01m, executor: "lari", provider: "anthropic")
        ]);

        var cli = Assert.Single(report.ByExecution, row => row.Executor == "claude-code");
        Assert.Equal("anthropic", cli.Provider);
        Assert.Equal("openai", Assert.Single(report.ByExecution, row => row.Executor == "codex").Provider);
        Assert.Equal("lari", Assert.Single(report.ByExecution, row => row.Executor == "lari").Executor);
        // The model table groups by the provider of the priced model, not by the execution kind.
        Assert.Equal(["anthropic", "openai"], report.ByModel.Select(row => row.Provider).Order().Distinct().ToArray());
    }

    [Fact]
    public async Task ARowGroupsUnderTheExecutingUserAndAgentNotTheSessionsOwn()
    {
        var owner = AgentId.Create();
        var executingAgent = AgentId.Create().Value.ToString();
        var session = new ChatSession(Guid.NewGuid(), Tenant, Now.AddHours(-5), "owner") { DefaultAgentId = owner };

        var report = await ReportAsync(
            [Chat(Now.AddHours(-4), 70, 0.7m, user: "executor", agent: executingAgent, session: session.Id.ToString())],
            [session]);

        // The session is counted under its creator and default agent; the usage under whoever ran the call.
        Assert.Equal(1, report.ByUser.Single(row => row.UserId == "owner").SessionCount);
        Assert.Equal(0, report.ByUser.Single(row => row.UserId == "owner").TotalTokens);
        Assert.Equal(70, report.ByUser.Single(row => row.UserId == "executor").TotalTokens);
        Assert.Equal(70, report.ByAgent.Single(row => row.AgentId == executingAgent).TotalTokens);
        Assert.Equal(1, report.ByAgent.Single(row => row.AgentId == owner.Value.ToString()).SessionCount);
    }

    [Fact]
    public async Task UsageLandsOnTheDayOfTheCallNotTheDayTheSessionWasCreated()
    {
        var session = new ChatSession(Guid.NewGuid(), Tenant, Now.AddDays(-5), "u1");

        var report = await ReportAsync([Chat(Now.AddDays(-1), 40, 0.4m, session: session.Id.ToString())], [session]);

        var created = report.DailyBuckets.Single(bucket => bucket.Date == DateOnly.FromDateTime(Now.AddDays(-5).UtcDateTime));
        var called = report.DailyBuckets.Single(bucket => bucket.Date == DateOnly.FromDateTime(Now.AddDays(-1).UtcDateTime));
        Assert.Equal((1, 0L, 0m), (created.SessionCount, created.TotalTokens, created.TotalCost));
        Assert.Equal((0, 40L, 0.4m), (called.SessionCount, called.TotalTokens, called.TotalCost));
    }

    [Fact]
    public async Task ADeletedSessionsUsageStays()
    {
        var gone = Guid.NewGuid().ToString(); // no session of this id exists any more

        var report = await ReportAsync([Chat(Now.AddHours(-2), 90, 0.9m, session: gone)]);

        Assert.Equal(0, report.SessionCount);
        Assert.Equal((90L, 0.9m), (report.TotalTokens, report.TotalCost));
    }

    [Fact]
    public async Task AChildsCostIsPartOfTheParentSessionAndOfTheReport()
    {
        var session = Guid.NewGuid().ToString();
        var report = await ReportAsync(
        [
            Chat(Now.AddHours(-3), 100, 1m, session: session, rootRun: "root"),
            Chat(Now.AddHours(-3), 30, 0.3m, session: session, rootRun: "root", model: "child-model")
        ]);

        Assert.Equal((130L, 1.3m), (report.TotalTokens, report.TotalCost));
        Assert.Equal(1.3m, report.ByUser.Single().TotalCost);
        Assert.Equal(2, report.ByModel.Count);
    }

    [Fact]
    public async Task ACallWithoutUsageShowsAsUnavailableAndUnpriced_NeverAsFree()
    {
        var report = await ReportAsync(
        [
            Chat(Now.AddHours(-3), 100, 1m),
            Chat(Now.AddHours(-2), 0, null, unavailable: true)
        ]);

        Assert.Equal(1, report.UnavailableCalls);
        var execution = Assert.Single(report.ByExecution);
        Assert.Equal((2, 1, 1L), (execution.Records, execution.UnpricedRecords, execution.UnavailableRecords));
        Assert.Equal(100, report.TotalTokens);
    }

    [Fact]
    public async Task SupportingMeansLedgerRowsThatAreNeitherChatCompletionsNorUnpricedGeneration()
    {
        var report = await ReportAsync(
        [
            Chat(Now.AddHours(-3), 100, 1m),
            new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.RagSearch, 20, Cost: 0.02m, Currency: "USD", Timestamp: Now.AddHours(-2)),
            new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.Reranking, 30, Cost: 0.03m, Currency: "USD", Timestamp: Now.AddHours(-2)),
            new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.GenerationUnpriced, 0, ModuleName: "fal", Model: "flux", Collection: "image", Timestamp: Now.AddHours(-2))
        ]);

        Assert.Equal((50L, 0.05m, 2), (report.Supporting.Tokens, report.Supporting.Cost, report.Supporting.Calls));
        Assert.Equal(150, report.TotalTokens);
        var unpriced = Assert.Single(report.ByGeneration);
        Assert.Equal(("image", 1, 0m), (unpriced.Kind, unpriced.UnpricedRecords, unpriced.Cost));
        Assert.DoesNotContain(report.EmbeddingByPurpose, row => row.Purpose == nameof(EmbeddingUsagePurpose.GenerationUnpriced));
    }
}
