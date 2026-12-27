using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The brand the host pinned a run to travels onto its usage ledger rows (the chat call, supporting model calls and embeddings made inside the
/// run's scope), and a host can list the rows of one brand. A row with no brand stays brand-less.
/// </summary>
public sealed class UsageBrandIdTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Row(string? brandId, int minutesAgo = 1)
        => new(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 10, "user-a", Timestamp: DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), BrandId: brandId);

    // ---------- the store ----------

    [Fact]
    public async Task Store_ListByBrandReturnsOnlyTheRowsOfThatBrandOfThatTenant()
    {
        var store = new InMemoryEmbeddingUsageStore();
        await store.RecordAsync(Row("brand-a"), Ct);
        await store.RecordAsync(Row("brand-b"), Ct);
        await store.RecordAsync(Row(null), Ct);
        await store.RecordAsync(Row("brand-a") with { TenantId = "other-tenant" }, Ct);

        var rows = await store.ListByBrandAsync(Tenant, "BRAND-A", cancellationToken: Ct);

        var row = Assert.Single(rows);
        Assert.Equal("brand-a", row.BrandId);
        Assert.Equal(Tenant, row.TenantId);
    }

    [Fact]
    public async Task Store_ListByBrandHonoursTheWindowAndTheLimitOldestFirst()
    {
        var store = new InMemoryEmbeddingUsageStore();
        foreach (var minutes in new[] { 50, 40, 30, 20, 10 }) await store.RecordAsync(Row("brand-a", minutes), Ct);

        var window = await store.ListByBrandAsync(Tenant, "brand-a", DateTimeOffset.UtcNow.AddMinutes(-45), DateTimeOffset.UtcNow.AddMinutes(-15), cancellationToken: Ct);
        var limited = await store.ListByBrandAsync(Tenant, "brand-a", limit: 2, cancellationToken: Ct);

        Assert.Equal(3, window.Count);
        Assert.True(window.SequenceEqual(window.OrderBy(row => row.Timestamp)));
        Assert.Equal(2, limited.Count);
        Assert.True(limited[0].Timestamp < limited[1].Timestamp);
    }

    [Fact]
    public async Task Store_ListByBrandRefusesABlankBrand()
    {
        var store = new InMemoryEmbeddingUsageStore();

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ListByBrandAsync(Tenant, " ", cancellationToken: Ct));
    }

    /// <summary>A host store that only implements the original members: the default brand listing still works over its pages.</summary>
    [Fact]
    public async Task Port_TheDefaultListByBrandFiltersTheWindowOfAStoreThatOnlyPages()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        await inner.RecordAsync(Row("brand-a", 30), Ct);
        await inner.RecordAsync(Row("brand-b", 20), Ct);
        await inner.RecordAsync(Row("brand-a", 10), Ct);
        IEmbeddingUsageStore host = new PagingOnlyStore(inner);

        var rows = await host.ListByBrandAsync(Tenant, "brand-a", cancellationToken: Ct);
        var windowed = await host.ListByBrandAsync(Tenant, "brand-a", until: DateTimeOffset.UtcNow.AddMinutes(-20), cancellationToken: Ct);

        Assert.Equal(2, rows.Count);
        Assert.Single(windowed);
        Assert.Single(await host.ListByBrandAsync(Tenant, "brand-a", limit: 1, cancellationToken: Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SumByBrand_AddsThePricedRowsOfThatBrandOfThatTenantPerUserAgentAndCurrency(bool pagingOnly)
    {
        var inner = new InMemoryEmbeddingUsageStore();
        IEmbeddingUsageStore store = pagingOnly ? new PagingOnlyStore(inner) : inner;
        var at = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
        EmbeddingUsageRecord Priced(string? brand, int minute, decimal cost, string currency = "USD", EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion)
            => new(Guid.CreateVersion7(), Tenant, purpose, 10, "user-a", AgentId: "agent-a", Cost: cost, Currency: currency, Timestamp: at.AddMinutes(minute), BrandId: brand);
        await inner.RecordAsync(Priced("brand-a", 0, 1m), Ct);
        await inner.RecordAsync(Priced("brand-a", 1, 2m), Ct);
        await inner.RecordAsync(Priced("brand-a", 2, 4m, "EUR"), Ct);
        await inner.RecordAsync(Priced("brand-a", 3, 8m, purpose: EmbeddingUsagePurpose.GenerationUnpriced), Ct);
        await inner.RecordAsync(Priced("brand-a", 10, 16m), Ct); // at the exclusive end
        await inner.RecordAsync(Priced("brand-b", 1, 32m), Ct);
        await inner.RecordAsync(Priced(null, 1, 64m), Ct);
        await inner.RecordAsync(Priced("brand-a", 1, 128m) with { TenantId = "other-tenant" }, Ct);

        var totals = await store.SumByBrandAsync(Tenant, "BRAND-A", at, at.AddMinutes(10), Ct);
        var everything = await store.SumByBrandAsync(Tenant, "brand-a", cancellationToken: Ct);

        Assert.Equal(3m, Assert.Single(totals, total => total.Currency == "USD").Cost);
        Assert.Equal(4m, Assert.Single(totals, total => total.Currency == "EUR").Cost);
        Assert.All(totals, total => Assert.Equal(("user-a", "agent-a"), (total.UserId, total.AgentId)));
        Assert.Equal(19m, Assert.Single(everything, total => total.Currency == "USD").Cost);
        Assert.Empty(await store.SumByBrandAsync(Tenant, "brand-z", cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SumByBrandAsync(Tenant, " ", cancellationToken: Ct));
    }

    private sealed class PagingOnlyStore(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
    }

    // ---------- attribution ----------

    [Fact]
    public void Scope_AnInnerScopeInheritsTheBrandOfTheOuterOneUnlessItNamesAnother()
    {
        using var outer = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", BrandId: "brand-a"));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, ModuleName: "memory")))
            Assert.Equal("brand-a", ModelCallUsageScope.Current!.BrandId);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, BrandId: "brand-b")))
            Assert.Equal("brand-b", ModelCallUsageScope.Current!.BrandId);
        Assert.Equal("brand-a", ModelCallUsageScope.Current!.BrandId);
    }

    [Fact]
    public void Scope_ATenantSwitchDoesNotCarryTheBrandOver()
    {
        using var outer = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", BrandId: "brand-a"));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution("tenant-2")))
            Assert.Null(ModelCallUsageScope.Current!.BrandId);
    }

    [Fact]
    public void Scope_ForATool_TakesTheBrandOfTheInvocationAndTreatsBlankAsNone()
    {
        var withBrand = new ToolInvocationContext("t1", "tool", "{}", new AgentRunId(Guid.NewGuid()), Tenant) { BrandId = "brand-a" };
        var blank = new ToolInvocationContext("t2", "tool", "{}", new AgentRunId(Guid.NewGuid()), Tenant) { BrandId = "  " };

        using (ModelCallUsageScope.BeginForTool(withBrand)) Assert.Equal("brand-a", ModelCallUsageScope.Current!.BrandId);
        using (ModelCallUsageScope.BeginForTool(blank)) Assert.Null(ModelCallUsageScope.Current!.BrandId);
    }

    [Fact]
    public async Task Recorder_WritesTheBrandOfTheScope()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = new DefaultModelCallUsageRecorder(UsageLedgerWriter.Over(store));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", BrandId: "brand-a")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.EntityExtraction, "openai", "gpt-4o-mini", new UsageDetails { InputTokenCount = 5, OutputTokenCount = 2 }, Ct);
        }

        Assert.Equal("brand-a", Assert.Single(await store.ListAsync(Tenant, cancellationToken: Ct)).BrandId);
    }

    [Fact]
    public async Task Tracker_WritesTheBrandOfTheAmbientScopeAndNoneOutsideOne()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u", BrandId: "brand-a")))
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, Tenant, 5, cancellationToken: Ct);
        await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, Tenant, 5, cancellationToken: Ct);

        var rows = await store.ListAsync(Tenant, cancellationToken: Ct);
        Assert.Equal(1, rows.Count(row => row.BrandId == "brand-a"));
        Assert.Equal(1, rows.Count(row => row.BrandId is null));
    }

    // ---------- the run ----------

    [Theory]
    [InlineData("brand-a")]
    [InlineData(null)]
    public async Task Run_TheChatCompletionRowCarriesTheBrandOfTheRequest(string? brandId)
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Stream());
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            sessionStore: new InMemoryChatStore(),
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "user-1", RunId = Guid.CreateVersion7(), BrandId = brandId },
                cancellationToken: Ct)
            .ToListAsync(cancellationToken: Ct);

        Assert.Equal(brandId, Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Ct)).BrandId);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20 }) } };
        await Task.CompletedTask;
    }
}
