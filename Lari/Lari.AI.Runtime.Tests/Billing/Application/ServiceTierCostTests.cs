using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The cost of a call is the price of the service tier the provider resolved (the <c>lari.bedrock.service_tier</c> note): a priority
/// call is billed at the priority price, an unpriced tier leaves the call unpriced, and the tier is stored on the ledger row.
/// </summary>
public sealed class ServiceTierCostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ModelPricing Tiered = new(
        "model-x", 1_000_000m, 2_000_000m,
        ServiceTierPrices: new Dictionary<string, ModelPricing>
        {
            ["priority"] = new("model-x", 1_750_000m, 3_500_000m),
            ["flex"] = new("model-x", 500_000m, 1_000_000m),
            ["batch"] = new("model-x", 500_000m, 1_000_000m)
        });

    private static readonly UsageDetails Usage = new() { InputTokenCount = 10, OutputTokenCount = 5 };

    private sealed class FixedPricing(ModelPricing? pricing) : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing);
    }

    private sealed class FakeChat(string? tier, CancellationTokenSource? cancelAfterText = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = Usage, ModelId = "model-x" };
            if (tier is not null) response.AdditionalProperties = new AdditionalPropertiesDictionary { [PricingServiceTiers.NoteKey] = tier };
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate { ModelId = "model-x", Contents = { new TextContent("Hello!") } };
            cancelAfterText?.Cancel();
            var usageUpdate = new ChatResponseUpdate { Contents = { new UsageContent(Usage) } };
            if (tier is not null) usageUpdate.AdditionalProperties = new AdditionalPropertiesDictionary { [PricingServiceTiers.NoteKey] = tier };
            yield return usageUpdate;
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("prov", null, "model-x") : null;

        public void Dispose() { }
    }

    private static async Task<EmbeddingUsageRecord> RecordSupportingAsync(string? tier)
    {
        var store = new InMemoryEmbeddingUsageStore();
        var recorder = new DefaultModelCallUsageRecorder(UsageLedgerWriter.Over(store), new FixedPricing(Tiered), new DefaultCostCalculator());
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t1")))
        {
            await SupportingModelCalls.ReportAsync(recorder, EmbeddingUsagePurpose.Reranking, new FakeChat(tier), await new FakeChat(tier).GetResponseAsync([], null, Ct), Ct);
        }

        return Assert.Single(await store.ListAsync("t1", cancellationToken: Ct));
    }

    [Fact]
    public async Task ARecorderReadsTheResolvedTierOfTheResponseAndBillsItsPrice()
    {
        var row = await RecordSupportingAsync("priority");

        Assert.Equal("priority", row.ServiceTier);
        Assert.Equal(1_750_000m * 10 / 1_000_000m * 1m + 3_500_000m * 5 / 1_000_000m, row.Cost); // 17.5 + 17.5
        Assert.Equal(35m, row.Cost);
    }

    [Fact]
    public async Task ADefaultOrMissingTierIsBilledAtTheStandardPrice()
    {
        var none = await RecordSupportingAsync(null);
        var standard = await RecordSupportingAsync("default");

        Assert.Null(none.ServiceTier);
        Assert.Equal(20m, none.Cost); // 10 in * 1 + 5 out * 2
        Assert.Equal("default", standard.ServiceTier);
        Assert.Equal(20m, standard.Cost);
    }

    [Theory]
    [InlineData("reserved")]
    [InlineData("something-new")]
    public async Task ATierWithoutAPriceIsRecordedUnpricedNeverAtTheStandardRate(string tier)
    {
        var row = await RecordSupportingAsync(tier);

        Assert.Equal(tier, row.ServiceTier);
        Assert.Null(row.Cost);
        Assert.False(row.UsageUnavailable);
        Assert.Equal(15, row.Tokens);
    }

    [Fact]
    public async Task TheCatalogTierPricesAreAddedToAProviderTableRowThatHasNone()
    {
        var catalog = new PricingCatalog([PricingCatalog.Parse("""
            {
              "schemaVersion": 1, "provider": "acme", "asOf": "2026-11-01", "currency": "USD", "sources": ["https://example.com"],
              "entries": [
                { "id": "m1", "displayName": "M1", "kind": "chat", "status": "verified",
                  "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 2 },
                  "serviceTiers": [ { "tier": "priority", "status": "verified", "prices": { "per_1m_input_tokens": 1.75, "per_1m_output_tokens": 3.5 } } ],
                  "sourceUrl": "https://example.com" }
              ]
            }
            """)]);
        var live = new ModelPricing("m1", 1, 2, PricePer1MCacheRead: 0.5m);
        var service = new PricingService([new Provider("acme", live)], catalog: catalog);

        var pricing = (await service.ResolveAsync("acme", "m1", Ct))!;

        Assert.Equal(PricingSources.Provider, pricing.Source);
        Assert.Equal(0.5m, pricing.Pricing.PricePer1MCacheRead); // the provider's own row still wins
        Assert.Equal(1.75m, pricing.Pricing.ForServiceTier("priority")!.PricePer1MInput);
        Assert.Null(pricing.Pricing.ForServiceTier("flex"));
    }

    [Theory]
    [InlineData("us.amazon.nova-pro-v1:0", 0.8, 3.2, 1.4, 5.6)]
    [InlineData("eu.amazon.nova-pro-v1:0", 0.8, 3.2, 1.4, 5.6)]
    [InlineData("amazon.nova-premier-v1:0", 2.5, 12.5, 4.375, 21.875)]
    [InlineData("global.amazon.nova-2-lite-v1:0", 0.3, 2.5, 0.525, 4.375)]
    [InlineData("us.amazon.nova-2-lite-v1:0", 0.33, 2.75, 0.5775, 4.8125)]
    public async Task ABedrockProfileOfTheEmbeddedCatalogResolvesItsPriorityPrice(string modelId, double input, double output, double priorityInput, double priorityOutput)
    {
        var service = new PricingService([new Provider("amazon-bedrock", new ModelPricing(modelId, (decimal)input, (decimal)output))], catalog: PricingCatalog.Embedded);

        var pricing = (await service.GetPricingAsync("amazon-bedrock", modelId, Ct))!;

        Assert.Equal((decimal)priorityInput, pricing.ForServiceTier("priority")!.PricePer1MInput);
        Assert.Equal((decimal)priorityOutput, pricing.ForServiceTier("priority")!.PricePer1MOutput);
        Assert.NotNull(pricing.ForServiceTier("flex"));
        Assert.Null(pricing.ForServiceTier("reserved"));
    }

    [Fact]
    public async Task CatalogTierPricesAreNotCombinedWithADifferentStandardRateOrAnotherModel()
    {
        var changed = new PricingService([new Provider("amazon-bedrock", new ModelPricing("us.amazon.nova-pro-v1:0", 0.9m, 3.2m))], catalog: PricingCatalog.Embedded);
        var other = new PricingService([new Provider("amazon-bedrock", new ModelPricing("us.amazon.nova-lite-v1:0", 0.06m, 0.24m))], catalog: PricingCatalog.Embedded);

        Assert.Null((await changed.GetPricingAsync("amazon-bedrock", "us.amazon.nova-pro-v1:0", Ct))!.ForServiceTier("priority"));
        Assert.Null((await other.GetPricingAsync("amazon-bedrock", "us.amazon.nova-lite-v1:0", Ct))!.ForServiceTier("priority"));
    }

    [Fact]
    public async Task TheAgentRuntimeBillsTheResolvedTierOfTheStreamAndStoresIt()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var row = await RunAsync(ledger, "priority");

        Assert.Equal("priority", row.ServiceTier);
        Assert.Equal(35m, row.Cost);
    }

    [Fact]
    public async Task TheAgentRuntimeLeavesAnUnpricedTierUnpriced()
    {
        var row = await RunAsync(new InMemoryEmbeddingUsageStore(), "reserved");

        Assert.Equal("reserved", row.ServiceTier);
        Assert.Null(row.Cost);
    }

    [Fact]
    public async Task TheAgentRuntimeBillsTheStandardPriceWhenNoTierIsReported()
    {
        var row = await RunAsync(new InMemoryEmbeddingUsageStore(), null);

        Assert.Null(row.ServiceTier);
        Assert.Equal(20m, row.Cost);
    }

    [Fact]
    public async Task ACancelledRunStillBillsTheTierOfTheUsageItReceived()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ledger = new InMemoryEmbeddingUsageStore();
        var row = await RunAsync(ledger, "priority", cts);

        Assert.Equal("priority", row.ServiceTier);
        Assert.Equal(35m, row.Cost);
    }

    [Fact]
    public async Task ACallServedInABatchIsBilledAtTheBatchPriceAndStoresTheTier()
    {
        var row = await RunAsync(new InMemoryEmbeddingUsageStore(), "batch", batch: true);

        Assert.Equal("batch", row.ServiceTier);
        Assert.Equal(10m, row.Cost); // 10 in * 0.5 + 5 out * 1
    }

    [Fact]
    public async Task ABatchMarkerTheProviderIgnoredDoesNotLowerThePrice()
    {
        var row = await RunAsync(new InMemoryEmbeddingUsageStore(), null, batch: true);

        Assert.Null(row.ServiceTier);
        Assert.Equal(20m, row.Cost);
    }

    private static async Task<EmbeddingUsageRecord> RunAsync(InMemoryEmbeddingUsageStore ledger, string? tier, CancellationTokenSource? cancel = null, bool batch = false)
    {
        var sessionStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TierAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: Ct);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(new FakeChat(tier, cancel)),
            sessionStore: sessionStore,
            pricingService: new FixedPricing(Tiered),
            costCalculator: new DefaultCostCalculator(),
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        try
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString(), UserId = "user-1", BatchProcessing = batch },
                    cancellationToken: cancel?.Token ?? Ct)
                .ToListAsync(cancellationToken: CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The cancellation may surface; the usage received before it is billed anyway.
        }

        return Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: Ct));
    }

    [Fact]
    public async Task RepricingUsesTheTierOfTheRowAndKeepsTheCostWhenTheTierHasNoPrice()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var at = new DateTimeOffset(2026, 4, 3, 12, 0, 0, TimeSpan.Zero);
        EmbeddingUsageRecord Row(string? tier, decimal? cost) => new(
            Guid.NewGuid(), "t1", EmbeddingUsagePurpose.ChatCompletion, 15, ModuleName: "p", Model: "model-x", Cost: cost, Timestamp: at,
            InputTokens: 10, OutputTokens: 5, ServiceTier: tier);
        var priority = Row("priority", 1m);
        var reserved = Row("reserved", 2m);
        await ledger.RecordAsync(priority, Ct);
        await ledger.RecordAsync(reserved, Ct);

        var service = new UsageRepricingService(ledger, null, new FixedPricing(Tiered), new DefaultCostCalculator(), null, null, new FixedClock(at.AddDays(1)));
        var result = await service.RepriceAsync("t1", "admin", new DateOnly(2026, 4, 3), new DateOnly(2026, 4, 3), dryRun: false, Ct);

        Assert.Equal((2L, 1L, 1L), (result.Rows, result.Changed, result.Skipped));
        var rows = await ledger.ListAsync("t1", limit: 10, cancellationToken: Ct);
        Assert.Equal(35m, rows.Single(row => row.Id == priority.Id).Cost);
        Assert.Equal(2m, rows.Single(row => row.Id == reserved.Id).Cost);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Provider(string name, params ModelPricing[] pricing) : IPricingProvider
    {
        public string ProviderName { get; } = name;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing.FirstOrDefault(p => p.ModelName == modelId));

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<ModelPricing>>(pricing);
    }
}
