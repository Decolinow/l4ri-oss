using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// HyDE expansion, reranking and graph entity extraction are model calls; they are written to the usage ledger with the
/// tenant (and session when there is one), the provider and model, the purpose, tokens and cost, and feed budgets and analytics.
/// </summary>
public sealed class SupportingModelCallUsageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private sealed class FakeChat(string text, UsageDetails? usage) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { Usage = usage, ModelId = "model-x" });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("prov", null, "model-default") : null;

        public void Dispose() { }
    }

    private sealed class FixedPricing(ModelPricing? pricing) : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing);
    }

    private sealed class ThrowingStore : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => throw new InvalidOperationException("db down");

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(string tenantId, string? userId = null, string? agentId = null,
            DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>([]);
    }

    private static DefaultModelCallUsageRecorder Recorder(IEmbeddingUsageStore store, ModelPricing? pricing = null)
        => new(UsageLedgerWriter.Over(store, new UsageLedgerOptions { WriteRetries = 1, RetryBaseDelayMs = 10 }), new FixedPricing(pricing), new DefaultCostCalculator());

    private static readonly ModelPricing Price = new("model-x", PricePer1MInput: 1_000_000m, PricePer1MOutput: 2_000_000m);

    [Fact]
    public async Task RecordsTenantSessionProviderModelPurposeTokensAndCost()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, Price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1", AgentId: "a1", ModuleName: "memory")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }, Ct);
        }

        var row = Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
        Assert.Equal((EmbeddingUsagePurpose.Reranking, "u1", "s1", "a1", "prov", "model-x"), (row.Purpose, row.UserId, row.SessionId, row.AgentId, row.ModuleName, row.Model));
        Assert.Equal((15, 10, 5, false), (row.Tokens, row.InputTokens, row.OutputTokens, row.UsageUnavailable));
        Assert.Equal(20m, row.Cost); // 10 in * 1 + 5 out * 2
    }

    [Fact]
    public async Task ACallWithoutReportedUsageIsEstimatedFromTheCharactersAndFlaggedEstimated()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, Price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1")))
        {
            // 400 characters in and 100 out: about 100 and 25 tokens at four characters per token.
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", null, null, new UsageSizeHint(400, 100), Ct);
        }

        var row = Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
        Assert.Equal((125, 100, 25), (row.Tokens, row.InputTokens, row.OutputTokens));
        Assert.True(row.IsEstimated);
        Assert.False(row.UsageUnavailable);
        Assert.Equal(100m + 50m, row.Cost); // priced like a reported call, flagged estimated
    }

    [Fact]
    public async Task EstimatesRoundUpAndAReportedCallIgnoresTheSizeHint()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", null, null, new UsageSizeHint(5, 1), Ct);
            await recorder.RecordAsync(
                EmbeddingUsagePurpose.Reranking, "prov", "model-x", new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }, null, new UsageSizeHint(4000, 4000), Ct);
        }

        var rows = (await store.ListAsync("t1", cancellationToken: Ct)).OrderBy(r => r.IsEstimated).ToArray();
        Assert.Equal((15, false), (rows[0].Tokens, rows[0].IsEstimated));
        Assert.Equal((3, 2, 1, true), (rows[1].Tokens, rows[1].InputTokens, rows[1].OutputTokens, rows[1].IsEstimated));
        Assert.Null(rows[1].Cost);
    }

    [Fact]
    public async Task ACallWithoutUsageAndWithoutAnySizeStaysUnavailable()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, Price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", null, Ct);
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", null, null, new UsageSizeHint(0, 0), Ct);
        }

        var rows = await store.ListAsync("t1", cancellationToken: Ct);
        Assert.All(rows, row => Assert.Equal((true, false, 0), (row.UsageUnavailable, row.IsEstimated, row.Tokens)));
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public async Task TheRerankerReportsThePromptAndTheAnswerSizeWhenTheProviderReportsNoUsage()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var reranker = new ChatModelReranker(new FakeChat("0,1", usage: null), usageRecorder: Recorder(store));
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1")))
        {
            await reranker.RerankAsync(
                "a question about reports",
                [
                    new("a", "first passage of text", 0.9, "vector", new Dictionary<string, object>()),
                    new("b", "second passage of text", 0.8, "vector", new Dictionary<string, object>())
                ],
                Ct);
        }

        var row = Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
        Assert.True(row.IsEstimated);
        Assert.True(row.InputTokens > 5);
        Assert.Equal(1, row.OutputTokens); // "0,1" is three characters
    }

    [Fact]
    public async Task RecorderIncludesReportedCacheWriteTokensInTheCost()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var price = new ModelPricing("model-x", 1m, 0m, PricePer1MCacheRead: 0.1m, PricePer1MCacheWrite: 0.5m);
        var recorder = Recorder(store, price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1")))
        {
            await recorder.RecordAsync(
                EmbeddingUsagePurpose.QueryExpansion,
                "prov",
                "model-x",
                new UsageDetails
                {
                    InputTokenCount = 1_000_000,
                    TotalTokenCount = 3_000_000,
                    CachedInputTokenCount = 1_000_000,
                    AdditionalCounts = new AdditionalPropertiesDictionary<long>
                    {
                        ["cache_write_input_tokens"] = 1_000_000
                    }
                },
                Ct);
        }

        var row = Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
        Assert.Equal(1.6m, row.Cost); // 1 input + 0.1 cache read + 0.5 cache write.
        Assert.Equal(3_000_000, row.Tokens);
    }

    [Fact]
    public async Task MissingUsageMetadataIsMarkedUnavailableNeverFree()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, Price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.QueryExpansion, "prov", "model-x", null, Ct);
            await recorder.RecordAsync(EmbeddingUsagePurpose.QueryExpansion, "prov", "model-x", new UsageDetails(), Ct);
        }

        var rows = await store.ListAsync("t1", cancellationToken: Ct);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.True(row.UsageUnavailable);
            Assert.Equal(0, row.Tokens);
            Assert.Null(row.Cost);
        });
    }

    [Fact]
    public async Task UnknownPriceLeavesCostUnknownAndOutOfSessionCallsStayAttributedToTheTenant()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, pricing: null);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.EntityExtraction, "prov", "model-x", new UsageDetails { InputTokenCount = 4, OutputTokenCount = 1 }, Ct);
        }

        var row = Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
        Assert.Null(row.SessionId);
        Assert.Null(row.UserId);
        Assert.Null(row.Cost);
        Assert.Equal(5, row.Tokens);
        Assert.False(row.UsageUnavailable);
    }

    [Fact]
    public async Task WithoutAScopeThereIsNoTenantToBillAndNothingIsRecorded_AndScopesDoNotLeak()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store);
        await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "p", "m", new UsageDetails { InputTokenCount = 1 }, Ct);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1")))
        {
            using (ModelCallUsageScope.Begin(new ModelCallAttribution("t2")))
                Assert.Equal("t2", ModelCallUsageScope.Current!.TenantId);
            Assert.Equal("t1", ModelCallUsageScope.Current!.TenantId);
        }

        Assert.Null(ModelCallUsageScope.Current);
        Assert.Empty(await store.ListAsync("t1", cancellationToken: Ct));
    }

    [Fact]
    public async Task ALedgerFailureDoesNotBreakTheCaller()
    {
        var recorder = Recorder(new ThrowingStore());
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution("t1"));
        await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "p", "m", new UsageDetails { InputTokenCount = 1 }, Ct);
    }

    [Fact]
    public async Task HydeRerankerAndEntityExtractorEachRecordTheirOwnPurpose()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(store, Price);
        var usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 };
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1", "u1", "s1")))
        {
            await new HydeQueryExpander(new FakeChat("Answer 1: some plausible answer text here", usage), recorder).ExpandAsync("q", 1, Ct);
            await new ChatModelReranker(new FakeChat("1,0", usage), usageRecorder: recorder)
                .RerankAsync("q", [new("a", "x", 1, "s"), new("b", "y", 1, "s")], Ct);
            await new ChatModelEntityExtractor(new FakeChat("[]", usage), recorder).ExtractAsync("Acme builds rockets", Ct);
        }

        var rows = await store.ListAsync("t1", cancellationToken: Ct);
        Assert.Equal(
            new[] { EmbeddingUsagePurpose.QueryExpansion, EmbeddingUsagePurpose.Reranking, EmbeddingUsagePurpose.EntityExtraction },
            rows.Select(r => r.Purpose).Order());
        Assert.All(rows, row => Assert.Equal(("prov", "model-x", 120), (row.ModuleName, row.Model, row.Tokens)));
    }

    [Fact]
    public async Task ComponentsStillWorkWithoutARecorder()
    {
        var reranked = await new ChatModelReranker(new FakeChat("1,0", null))
            .RerankAsync("q", [new("a", "x", 1, "s"), new("b", "y", 1, "s")], Ct);
        Assert.Equal(["b", "a"], reranked.Select(r => r.Id));
    }

    [Fact]
    public async Task AnalyticsCountsEstimatedEmbeddingCalls_AndKeepsTheirTokens()
    {
        var usage = new InMemoryEmbeddingUsageStore();
        await usage.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), "t-est", EmbeddingUsagePurpose.RagIngest, 10, Timestamp: Now, Cost: 0m), Ct);
        await usage.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), "t-est", EmbeddingUsagePurpose.RagIngest, 5, Timestamp: Now, Cost: 0m, IsEstimated: true), Ct);

        var report = await new UsageAnalyticsService(new InMemoryChatStore(), usage)
            .GetReportAsync("t-est", Now.AddDays(-1), Now.AddMinutes(1), Ct);

        var ingest = Assert.Single(report.EmbeddingByPurpose, row => row.Purpose == nameof(EmbeddingUsagePurpose.RagIngest));
        Assert.Equal((15L, 1, 0), (ingest.Tokens, ingest.EstimatedCalls, ingest.UnavailableCalls));
    }

    [Fact]
    public async Task LedgerRowsFeedAnalyticsAndBudgetsEvenInsideASession()
    {
        var sessions = new InMemoryChatStore();
        var usage = new InMemoryEmbeddingUsageStore();
        var recorder = Recorder(usage, Price);
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t", "u", "s1")))
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", new UsageDetails { InputTokenCount = 30, OutputTokenCount = 10 }, Ct);
            await recorder.RecordAsync(EmbeddingUsagePurpose.Reranking, "prov", "model-x", null, Ct);
        }
        var budgetStore = new InMemoryBudgetStore();
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: 1_000_000), Ct);

        var report = await new UsageAnalyticsService(sessions, usage)
            .GetReportAsync("t", Now.AddDays(-1), Now.AddMinutes(1), Ct);
        var reranking = Assert.Single(report.EmbeddingByPurpose, row => row.Purpose == nameof(EmbeddingUsagePurpose.Reranking));
        Assert.Equal((40L, 1), (reranking.Tokens, reranking.UnavailableCalls));
        Assert.Equal(40, report.TotalTokens);

        var status = await new BudgetService(budgetStore, usage).GetStatusAsync("t", cancellationToken: Ct);
        Assert.Equal(40, status.CurrentUsage);
    }
}
