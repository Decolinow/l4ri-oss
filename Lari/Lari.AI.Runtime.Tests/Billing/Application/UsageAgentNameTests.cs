using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The ledger row keeps the name its agent had when it was written, and the report names an agent from the agent store first, then from that
/// snapshot (flagged deleted), and never by the raw id: the usage of a deleted (for example transient test) agent stays readable.
/// </summary>
public sealed class UsageAgentNameTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Row(string? agentId, string? agentName, int daysAgo = 1, EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion)
        => new(Guid.CreateVersion7(), Tenant, purpose, 10, "user-a", null, null, agentId, "openrouter", "gpt-4o", 0.5m, "USD",
            DateTimeOffset.UtcNow.AddDays(-daysAgo), InputTokens: 10, OutputTokens: 0, Executor: "lari", AgentName: agentName);

    private static AgentDefinition NewAgent(string name) => AgentDefinitions.CreateDefault(name, "d", "p") with { TenantId = Tenant };

    // ---------- the label rule ----------

    [Fact]
    public void Label_TheCurrentNameWinsAndIsNotDeleted() => Assert.Equal(("Current", false), AgentLabelResolver.Resolve(" Current ", "Snapshot"));

    [Fact]
    public void Label_AnAgentThatIsGoneUsesTheSnapshotAndIsDeleted() => Assert.Equal(("Snapshot", true), AgentLabelResolver.Resolve(null, "Snapshot"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Label_AGoneAgentWithoutASnapshotHasNoNameAndIsDeleted(string? snapshot) => Assert.Equal(((string?)null, true), AgentLabelResolver.Resolve(null, snapshot));

    [Fact]
    public void ShortId_IsTheFirstEightCharacters()
    {
        Assert.Equal("3f2a9c1d", AgentLabelResolver.ShortId("3f2a9c1d-0000-4000-8000-000000000000"));
        Assert.Equal("abc", AgentLabelResolver.ShortId("abc"));
    }

    // ---------- the report ----------

    private static async Task<(UsageAnalyticsService Service, InMemoryAgentRegistry Agents)> ServiceAsync(params EmbeddingUsageRecord[] rows)
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        foreach (var row in rows) await ledger.RecordAsync(row, Ct);
        var agents = new InMemoryAgentRegistry();
        return (new UsageAnalyticsService(new InMemoryChatStore(), ledger, new InMemoryGenerationUsageStore(), agentRegistry: agents), agents);
    }

    private static Task<UsageAnalyticsReport> ReportAsync(UsageAnalyticsService service)
        => service.GetReportAsync(Tenant, DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow, Ct).AsTask();

    [Fact]
    public async Task Report_AnExistingAgentShowsItsCurrentNameNotDeleted()
    {
        var agent = NewAgent("Ops assistant");
        var (service, agents) = await ServiceAsync(Row(agent.Id.Value.ToString(), "Ops assistant"));
        agents.Register(agent);

        var report = await ReportAsync(service);

        var row = Assert.Single(report.ByAgent);
        Assert.Equal("Ops assistant", row.AgentName);
        Assert.False(row.Deleted);
        var execution = Assert.Single(report.ByExecution);
        Assert.Equal("Ops assistant", execution.AgentName);
        Assert.False(execution.Deleted);
    }

    [Fact]
    public async Task Report_ARenamedAgentFollowsTheNewName()
    {
        var agent = NewAgent("Ops assistant v2");
        var (service, agents) = await ServiceAsync(Row(agent.Id.Value.ToString(), "Ops assistant"));
        agents.Register(agent);

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Equal("Ops assistant v2", row.AgentName);
        Assert.False(row.Deleted);
    }

    [Fact]
    public async Task Report_ADeletedAgentShowsTheSnapshotNameAndIsFlaggedDeleted()
    {
        var agent = NewAgent("lari-demo-tmp-hooks");
        var (service, agents) = await ServiceAsync(Row(agent.Id.Value.ToString(), "lari-demo-tmp-hooks"));
        agents.Register(agent);
        await agents.DeleteAsync(agent.Id, Tenant, Ct);

        var report = await ReportAsync(service);

        var row = Assert.Single(report.ByAgent);
        Assert.Equal("lari-demo-tmp-hooks", row.AgentName);
        Assert.True(row.Deleted);
        Assert.Equal(agent.Id.Value.ToString(), row.AgentId);
        var execution = Assert.Single(report.ByExecution);
        Assert.Equal("lari-demo-tmp-hooks", execution.AgentName);
        Assert.True(execution.Deleted);
    }

    [Fact]
    public async Task Report_ADeletedAgentWhoseRowsCarryNoNameHasNoNameAndIsDeleted()
    {
        var (service, _) = await ServiceAsync(Row(Guid.NewGuid().ToString(), null));

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Null(row.AgentName);
        Assert.True(row.Deleted);
    }

    [Fact]
    public async Task Report_TheSnapshotOfTheNewestDayWinsAcrossRenames()
    {
        var id = Guid.NewGuid().ToString();
        var (service, _) = await ServiceAsync(Row(id, "Old name", daysAgo: 3), Row(id, "Newer name", daysAgo: 1), Row(id, "Zzz older day", daysAgo: 2));

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Equal("Newer name", row.AgentName);
    }

    [Fact]
    public async Task Report_UnattributedUsageHasNoAgentNameAndIsNotDeleted()
    {
        var (service, _) = await ServiceAsync(Row(null, null, purpose: EmbeddingUsagePurpose.RagIngest));

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Null(row.AgentId);
        Assert.Null(row.AgentName);
        Assert.False(row.Deleted);
    }

    [Fact]
    public async Task Report_WithoutAnAgentRegistryTheSnapshotIsUsedAndNothingIsFlagged()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        await ledger.RecordAsync(Row(Guid.NewGuid().ToString(), "Snap"), Ct);
        var service = new UsageAnalyticsService(new InMemoryChatStore(), ledger);

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Equal("Snap", row.AgentName);
        Assert.False(row.Deleted);
    }

    [Fact]
    public async Task Report_AnAgentStoreThatCannotAnswerDoesNotCallTheAgentDeleted()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        await ledger.RecordAsync(Row(Guid.NewGuid().ToString(), "Snap"), Ct);
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("agent store down"));
        var service = new UsageAnalyticsService(new InMemoryChatStore(), ledger, agentRegistry: registry.Object);

        var row = Assert.Single((await ReportAsync(service)).ByAgent);

        Assert.Equal("Snap", row.AgentName);
        Assert.False(row.Deleted);
    }

    // ---------- the ledger writer ----------

    private static (UsageLedgerWriter Writer, InMemoryEmbeddingUsageStore Store) Writer(IAgentRegistry? agents = null)
    {
        var store = new InMemoryEmbeddingUsageStore();
        return (new UsageLedgerWriter(store, agents: agents), store);
    }

    [Fact]
    public async Task Writer_KeepsTheNameOfTheCallSiteTrimmedAndClipped()
    {
        var (writer, store) = Writer();
        var id = Guid.NewGuid().ToString();

        await writer.WriteAsync(Row(id, "  " + new string('x', 500) + "  "), Ct);
        await writer.WriteAsync(Row(id, "   "), Ct);

        var rows = await store.ListAsync(Tenant, cancellationToken: Ct);
        Assert.Contains(rows, row => row.AgentName == new string('x', EmbeddingUsageRecord.AgentNameMaxLength));
        Assert.Contains(rows, row => row.AgentName is null);
    }

    [Fact]
    public async Task Writer_FillsTheNameFromTheAgentStoreWhenTheCallSiteOnlyKnewTheId()
    {
        var agents = new InMemoryAgentRegistry();
        var agent = NewAgent("Memory agent");
        agents.Register(agent);
        var (writer, store) = Writer(agents);

        await writer.WriteAsync(Row(agent.Id.Value.ToString(), null, purpose: EmbeddingUsagePurpose.RagSearch), Ct);
        await writer.WriteAsync(Row(null, null), Ct);
        await writer.WriteAsync(Row(Guid.NewGuid().ToString(), null), Ct);

        var rows = await store.ListAsync(Tenant, cancellationToken: Ct);
        Assert.Equal(1, rows.Count(row => row.AgentName == "Memory agent"));
        Assert.Equal(2, rows.Count(row => row.AgentName is null));
    }

    [Fact]
    public async Task Writer_AFailingAgentStoreNeverStopsTheWrite()
    {
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("agent store down"));
        var (writer, store) = Writer(registry.Object);

        await writer.WriteAsync(Row(Guid.NewGuid().ToString(), null), Ct);

        Assert.Null(Assert.Single(await store.ListAsync(Tenant, cancellationToken: Ct)).AgentName);
    }

    [Fact]
    public async Task Writer_ACancelledCallerWithAnIdOnlyRowStillParksTheRow()
    {
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var root = Path.Combine(Path.GetTempPath(), "lari-agent-name-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new UsageLedgerOutbox(root, 1024 * 1024, "pod-a");
            var writer = new UsageLedgerWriter(new InMemoryEmbeddingUsageStore(), new UsageLedgerOptions { WriteRetries = 0 }, outbox, agents: registry.Object);
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            // The name lookup is cancelled with the caller and gives up quietly; the row is still owed: the store refuses the cancelled
            // call, so the row is parked in the outbox before the cancellation is passed on.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await writer.WriteAsync(Row(Guid.NewGuid().ToString(), null), cancelled.Token));

            Assert.Equal(1, outbox.PendingCount());
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // ---------- attribution ----------

    [Fact]
    public async Task Tracker_TakesTheAmbientAgentNameForTheAmbientAgentOnly()
    {
        var (writer, store) = Writer();
        var tracker = new DefaultEmbeddingUsageTracker(writer);
        var outer = Guid.NewGuid().ToString();

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", AgentId: outer, AgentName: "Outer agent")))
        {
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, Tenant, 5, cancellationToken: Ct);
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, Tenant, 5, agentId: Guid.NewGuid().ToString(), cancellationToken: Ct);
        }

        var rows = await store.ListAsync(Tenant, cancellationToken: Ct);
        Assert.Equal(["Outer agent"], rows.Where(row => row.AgentId == outer).Select(row => row.AgentName));
        Assert.Equal([(string?)null], rows.Where(row => row.AgentId != outer).Select(row => row.AgentName));
    }

    [Fact]
    public async Task Recorder_WritesTheAgentNameOfTheScope()
    {
        var (writer, store) = Writer();
        var recorder = new DefaultModelCallUsageRecorder(writer);

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", AgentId: Guid.NewGuid().ToString(), AgentName: "Extractor agent")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.EntityExtraction, "openai", "gpt-4o-mini", new UsageDetails { InputTokenCount = 5, OutputTokenCount = 2 }, Ct);
        }

        Assert.Equal("Extractor agent", Assert.Single(await store.ListAsync(Tenant, cancellationToken: Ct)).AgentName);
    }

    [Fact]
    public void Scope_AnInnerScopeForAnotherAgentDoesNotInheritTheOuterName()
    {
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        using var outer = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", AgentId: a, AgentName: "Agent A"));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, ModuleName: "memory")))
            Assert.Equal(("Agent A", a), (ModelCallUsageScope.Current!.AgentName, ModelCallUsageScope.Current.AgentId));
        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, AgentId: a)))
            Assert.Equal("Agent A", ModelCallUsageScope.Current!.AgentName);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, AgentId: b)))
            Assert.Null(ModelCallUsageScope.Current!.AgentName);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, AgentId: b, AgentName: "Agent B")))
            Assert.Equal("Agent B", ModelCallUsageScope.Current!.AgentName);
    }
}
