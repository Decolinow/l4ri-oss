using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Extensions.Web.RunHistory;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.RunHistory;

/// <summary>The page of the run history is enriched with one grouped query per kind, never one per row.</summary>
public sealed class RunHistoryServiceTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheBrandFilterIsTrimmedNarrowsTheQueryAndIsNamedInTheAudit()
    {
        var history = new RunHistoryService(new Mock<IRunStore>().Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector(null));
        var filters = new RunHistoryFilters { BrandId = " acme ", Count = "exact" };

        var (query, error) = history.BuildQuery(filters, "t", ownerUserId: null, mayChooseOwner: true);

        Assert.Null(error);
        Assert.Equal("acme", query!.BrandId);
        Assert.Contains("brandId", RunHistoryService.SetFilterNames(filters));
    }

    [Fact]
    public async Task AFullPageAsksTheStoreForChildrenOnceAndTheLedgerForCostOnce()
    {
        var agent = new AgentId(Guid.NewGuid());
        var runs = Enumerable.Range(0, 50)
            .Select(index => new AgentRun(AgentRunId.Create(), agent, new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "input", "t", At.AddMinutes(-index))
            {
                UserId = "u", AgentName = "Billing", InputPreview = "preview " + index, CompletedAt = At.AddMinutes(-index).AddSeconds(5)
            })
            .ToArray();
        var store = new Mock<IRunStore>();
        store.Setup(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunSearchPage(runs, null));
        store.Setup(s => s.CountChildRunsAsync("t", It.IsAny<IReadOnlyCollection<AgentRunId>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, int> { [runs[0].Id.Value] = 3 });
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(agent, "t", It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentDefinitions.CreateDefault("Billing now", "d", "p"));
        var ledger = new Mock<IEmbeddingUsageStore>();
        ledger.Setup(l => l.SumCostByRunAsync("t", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RunCostSummary(runs[1].Id.Value.ToString("D"), "USD", 0.5m, false)]);
        var history = new RunHistoryService(store.Object, registry.Object, new RunCursorProtector(), users: null, ledger.Object);

        var (body, returned) = await history.ListAsync(new RunSearchQuery("t"), Ct);

        Assert.Equal(50, returned);
        store.Verify(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(s => s.CountChildRunsAsync("t", It.Is<IReadOnlyCollection<AgentRunId>>(ids => ids.Count == 50), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.SumCostByRunAsync("t", It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 50), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        // One agent on the page: one registry lookup, not fifty.
        registry.Verify(r => r.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(body);
    }

    [Fact]
    public async Task ARestrictedReaderIsNotHandedAnEmptyPageThatPromisesMore()
    {
        AgentRun Run(string brand) => new(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "input", "t", At)
        {
            UserId = "u",
            BrandId = brand
        };
        var next = RunSearchCursor.After(Run("other"), new RunSearchQuery("t").Sort);
        var store = new Mock<IRunStore>();
        store.SetupSequence(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunSearchPage([Run("other")], next))
            .ReturnsAsync(new RunSearchPage([Run("mine")], null));
        store.Setup(s => s.CountChildRunsAsync("t", It.IsAny<IReadOnlyCollection<AgentRunId>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        var history = new RunHistoryService(store.Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector());

        var (body, returned) = await history.ListAsync(new RunSearchQuery("t"), Ct, run => ValueTask.FromResult(run.BrandId == "mine"));

        Assert.Equal(1, returned);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(body).GetProperty("hasMore").GetBoolean());
    }

    [Theory]
    [InlineData(AgentRunState.Running, 4, true)]
    [InlineData(AgentRunState.Running, 2, false)]
    [InlineData(AgentRunState.Running, null, true)]
    [InlineData(AgentRunState.WaitingForApproval, 60, false)]
    public async Task ARunningRunWhoseWorkerStoppedReportingIsMarkedOverdue(AgentRunState state, int? heartbeatMinutesAgo, bool overdue)
    {
        var run = new AgentRun(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), state, "input", "t", At.AddHours(-2))
        {
            UserId = "u",
            LastHeartbeatAt = heartbeatMinutesAgo is { } minutes ? At.AddMinutes(-minutes) : null
        };
        var store = new Mock<IRunStore>();
        store.Setup(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RunSearchPage([run], null));
        store.Setup(s => s.CountChildRunsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<AgentRunId>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(At);
        var history = new RunHistoryService(store.Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector(), timeProvider: clock.Object);

        var (body, _) = await history.ListAsync(new RunSearchQuery("t"), Ct);

        var item = System.Text.Json.JsonSerializer.SerializeToElement(body).GetProperty("items")[0];
        Assert.Equal(overdue, item.GetProperty("heartbeatOverdue").GetBoolean());
    }

    [Fact]
    public async Task AnEmptyPageAsksNothingMore_AndAFailingLedgerOrRegistryNeverFailsTheList()
    {
        var store = new Mock<IRunStore>();
        store.Setup(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RunSearchPage([], null));
        var ledger = new Mock<IEmbeddingUsageStore>();
        var history = new RunHistoryService(store.Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector(), users: null, ledger.Object);

        var (_, returned) = await history.ListAsync(new RunSearchQuery("t"), Ct);

        Assert.Equal(0, returned);
        store.Verify(s => s.CountChildRunsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<AgentRunId>>(), It.IsAny<CancellationToken>()), Times.Never);
        ledger.Verify(l => l.SumCostByRunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);

        var one = new AgentRun(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Running, "input", "t", At) { UserId = "u" };
        store.Setup(s => s.SearchAsync(It.IsAny<RunSearchQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RunSearchPage([one], null));
        store.Setup(s => s.CountChildRunsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<AgentRunId>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        ledger.Setup(l => l.SumCostByRunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ledger down"));
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("registry down"));

        var (_, afterFailures) = await new RunHistoryService(store.Object, registry.Object, new RunCursorProtector(), users: null, ledger.Object).ListAsync(new RunSearchQuery("t"), Ct);

        Assert.Equal(1, afterFailures);
    }

    [Fact]
    public void TheQueryBuilderNamesTheRulesBeforeTheStoreSeesTheRequest()
    {
        var history = new RunHistoryService(new Mock<IRunStore>().Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector());

        var (query, error) = history.BuildQuery(new RunHistoryFilters { State = ["Failed,TimedOut", "completed"], Q = " order ", IncludeChildren = false, Sort = "duration_desc", Count = "exact" }, "t", ownerUserId: "u", mayChooseOwner: false);

        Assert.Null(error);
        Assert.Equal([AgentRunState.Failed, AgentRunState.TimedOut, AgentRunState.Completed], query!.States);
        Assert.Equal("order", query.Text);
        Assert.Equal(("u", false, RunSearchSort.DurationDesc, RunCountMode.Exact), (query.OwnerUserId, query.IncludeChildren, query.Sort, query.Count));

        // The caller's owner filter wins over a requested user on the administrator route when one is forced, and is free otherwise.
        var (adminQuery, _) = history.BuildQuery(new RunHistoryFilters { UserId = " someone " }, "t", ownerUserId: null, mayChooseOwner: true);
        Assert.Equal("someone", adminQuery!.OwnerUserId);
        Assert.Equal("count_requires_filter", history.BuildQuery(new RunHistoryFilters { Count = "exact" }, "t", null, true).Error!.Code);
        Assert.Equal("invalid_cursor", history.BuildQuery(new RunHistoryFilters { Cursor = "v1.forged" }, "t", null, true).Error!.Code);
    }

    [Fact]
    public void AnExactCountIsRefusedOnlyWhenNothingNarrowsTheSet_TheOwnerOfTheOwnRouteDoes()
    {
        var history = new RunHistoryService(new Mock<IRunStore>().Object, new Mock<IAgentRegistry>().Object, new RunCursorProtector());

        // The own route (ownerUserId set) is already narrowed to the caller, so a bare exact count is allowed.
        var (own, ownError) = history.BuildQuery(new RunHistoryFilters { Count = "exact" }, "t", ownerUserId: "u", mayChooseOwner: false);
        Assert.Null(ownError);
        Assert.Equal(RunCountMode.Exact, own!.Count);

        // The administrator route spans every user: refused without a filter, allowed with one (a user, a state, a text, a period...).
        Assert.Equal("count_requires_filter", history.BuildQuery(new RunHistoryFilters { Count = "exact" }, "t", null, true).Error!.Code);
        Assert.Null(history.BuildQuery(new RunHistoryFilters { Count = "exact", UserId = "someone" }, "t", null, true).Error);
        Assert.Null(history.BuildQuery(new RunHistoryFilters { Count = "exact", State = ["Failed"] }, "t", null, true).Error);
    }
}
