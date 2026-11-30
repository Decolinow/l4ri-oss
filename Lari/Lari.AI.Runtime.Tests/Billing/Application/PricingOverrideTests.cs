using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// Host-wide price overrides: the first layer of price resolution, for any model kind. They are used by usage costing,
/// match provider and model keys the way usage recording names them, and reverting restores the table price.
/// </summary>
public sealed class PricingOverrideTests
{
    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "aliases": ["acme-chat"], "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "m1", "displayName": "M1", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 2 }, "sourceUrl": "https://example.com" },
            { "id": "pic", "displayName": "Pic", "kind": "image", "status": "verified",
              "prices": { "per_image": 0.04 }, "sourceUrl": "https://example.com" }
          ]
        }
        """)]);

    private static EmbeddingPricingOverride Override(
        string provider,
        string model,
        decimal input,
        decimal? output = 4m,
        string? kind = PricingKinds.Chat,
        Dictionary<string, decimal>? extra = null,
        List<PricingOverrideTier>? tiers = null)
    {
        var prices = new Dictionary<string, decimal> { [PricingUnits.Per1MInputTokens] = input };
        if (output is { } value) prices[PricingUnits.Per1MOutputTokens] = value;
        foreach (var pair in extra ?? []) prices[pair.Key] = pair.Value;
        return new EmbeddingPricingOverride(
            Guid.NewGuid(), provider, model, input, "USD", DateTimeOffset.UtcNow, "admin",
            kind, "negotiated rate", prices, tiers);
    }

    private static (PricingService Service, InMemoryEmbeddingPricingOverrideStore Store) Create()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        return (new PricingService([], catalog: Catalog(), overrides: store), store);
    }

    private static decimal Cost(ModelPricing pricing, int input = 10_000, int output = 2_000)
        => new DefaultCostCalculator().Calculate(new TokenUsage(input, output), pricing);

    [Fact]
    public async Task ChatOverrideReplacesTheCatalogPriceAndRevertRestoresIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        Assert.Equal(0.014m, Cost((await service.GetPricingAsync("acme", "m1", ct))!));

        var pricingOverride = Override("acme", "m1", 10m, 20m);
        await store.UpsertAsync(pricingOverride, ct);
        var resolution = await service.ResolveAsync("acme", "m1", ct);

        Assert.Equal(PricingSources.Override, resolution!.Source);
        Assert.Equal(0.14m, Cost(resolution.Pricing));

        await store.DeleteAsync(pricingOverride.Id, ct);
        var reverted = await service.ResolveAsync("acme", "m1", ct);
        Assert.Equal(PricingSources.Catalog, reverted!.Source);
        Assert.Equal(0.014m, Cost(reverted.Pricing));
    }

    [Fact]
    public async Task OverrideCarriesCacheRatesLongContextTiersAndOneHourWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        await store.UpsertAsync(Override(
            "acme", "m1", 1m, 2m,
            extra: new()
            {
                [PricingUnits.Per1MCacheReadTokens] = 0.1m,
                [PricingUnits.Per1MCacheWriteTokens] = 1.25m,
                [PricingUnits.Per1MCacheWrite1hTokens] = 2m
            },
            tiers: [new PricingOverrideTier(200_000, new Dictionary<string, decimal>
            {
                [PricingUnits.Per1MInputTokens] = 3m,
                [PricingUnits.Per1MOutputTokens] = 6m
            })]), ct);

        var pricing = (await service.GetPricingAsync("acme", "m1", ct))!;

        Assert.Equal(0.1m, pricing.PricePer1MCacheRead);
        Assert.Equal(1.25m, pricing.PricePer1MCacheWrite);
        Assert.Equal(2m, pricing.PricePer1MCacheWrite1h);
        Assert.Equal(3m, Assert.Single(pricing.Tiers!).PricePer1MInput);
        var longContext = new DefaultCostCalculator().Calculate(new TokenUsage(300_000, 1_000_000), pricing);
        Assert.Equal(0.9m + 6m, longContext);
    }

    [Fact]
    public async Task OverrideCanPriceAModelNoTableLists()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        Assert.Null(await service.GetPricingAsync("self-hosted", "my-llama", ct));

        await store.UpsertAsync(Override("self-hosted", "my-llama", 0.2m, 0.4m), ct);

        var pricing = await service.GetPricingAsync("self-hosted", "my-llama", ct);
        Assert.Equal(0.4m, pricing!.PricePer1MOutput);
    }

    [Theory]
    [InlineData("openrouter", "anthropic/claude-haiku-5-5", "openrouter", "anthropic/claude-haiku-5-5")]
    [InlineData("openrouter", "anthropic/claude-haiku-5-5", "openrouter", "claude-haiku-5-5")]
    [InlineData("openrouter", "claude-haiku-5-5", "OpenRouter", "anthropic/Claude-Haiku-5-5")]
    [InlineData("amazon-bedrock", "global.claude-haiku-5-5", "amazon-bedrock", "global.claude-haiku-5-5")]
    [InlineData("amazon-bedrock", "us.claude-haiku-5-5", "amazon-bedrock", "us.claude-haiku-5-5")]
    [InlineData("amazon-bedrock", "anthropic/us.claude-haiku-5-5", "amazon-bedrock", "us.claude-haiku-5-5")]
    [InlineData("acme", "m9", "acme-chat", "m9")]
    public async Task OverrideMatchesProviderAndModelKeysTheUsageRecorderUses(
        string overrideProvider, string overrideModel, string lookupProvider, string lookupModel)
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        await store.UpsertAsync(Override(overrideProvider, overrideModel, 7m, 9m), ct);

        var resolution = await service.ResolveAsync(lookupProvider, lookupModel, ct);

        Assert.Equal(PricingSources.Override, resolution!.Source);
        Assert.Equal(7m, resolution.Pricing.PricePer1MInput);
    }

    [Fact]
    public async Task OverrideDoesNotLeakToAnotherProviderOrModel()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        await store.UpsertAsync(Override("openrouter", "claude-haiku-5-5", 7m, 9m), ct);

        Assert.Null(await service.ResolveAsync("anthropic", "claude-haiku-5-5", ct));
        Assert.Null(await service.ResolveAsync("openrouter", "claude-haiku-5-6", ct));
    }

    [Fact]
    public async Task InferenceProfileVariantsOfTheSameModelAreNeverRepricedByOneOverride()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        // The real catalog prices the bare, the global and the geographic Nova 2 Lite ids differently.
        var service = new PricingService([], catalog: PricingCatalog.Embedded, overrides: store);
        const string bare = "amazon.nova-2-lite-v1:0";
        const string global = "global.amazon.nova-2-lite-v1:0";
        Assert.Equal(0.33m, (await service.GetPricingAsync("amazon-bedrock", bare, ct))!.PricePer1MInput);
        Assert.Equal(0.30m, (await service.GetPricingAsync("amazon-bedrock", global, ct))!.PricePer1MInput);

        await store.UpsertAsync(Override("amazon-bedrock", bare, 9m, 9m), ct);

        Assert.Equal(PricingSources.Override, (await service.ResolveAsync("amazon-bedrock", bare, ct))!.Source);
        var untouched = await service.ResolveAsync("amazon-bedrock", global, ct);
        Assert.Equal(PricingSources.Catalog, untouched!.Source);
        Assert.Equal(0.30m, untouched.Pricing.PricePer1MInput);
        // The provider alias used by the catalog resolves to the same override.
        Assert.Equal(PricingSources.Override, (await service.ResolveAsync("amazon", bare, ct))!.Source);
    }

    [Fact]
    public async Task AnExactModelOverrideBeatsAVendorPrefixedOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        await store.UpsertAsync(Override("openrouter", "anthropic/claude-x", 1m, 1m), ct);
        await store.UpsertAsync(Override("openrouter", "claude-x", 2m, 2m), ct);

        Assert.Equal(2m, (await service.GetPricingAsync("openrouter", "claude-x", ct))!.PricePer1MInput);
        Assert.Equal(1m, (await service.GetPricingAsync("openrouter", "anthropic/claude-x", ct))!.PricePer1MInput);
    }

    [Theory]
    [InlineData("us.x", "global.x")]
    [InlineData("us.x", "x")]
    [InlineData("global.x", "x")]
    [InlineData("x", "y")]
    public void ModelKeysNeverEquateDifferentVariants(string left, string right)
        => Assert.False(PricingModelKeys.Matches(left, right));

    [Fact]
    public async Task UnitPricesComeFromTheOverrideThenTheCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        var fromCatalog = await service.ResolveUnitPriceAsync("acme", "pic", PricingUnits.PerImage, ct);
        Assert.Equal((0.04m, PricingSources.Catalog), (fromCatalog!.Price, fromCatalog.Source));

        var pricingOverride = Override(
            "acme", "pic", 0m, output: null, kind: "image",
            extra: new() { [PricingUnits.PerImage] = 0.09m });
        await store.UpsertAsync(pricingOverride, ct);
        var overridden = await service.ResolveUnitPriceAsync("acme", "pic", PricingUnits.PerImage, ct);
        Assert.Equal((0.09m, PricingSources.Override), (overridden!.Price, overridden.Source));
        // A media override never becomes a token price.
        Assert.Null(await service.GetPricingAsync("acme", "pic", ct));

        await store.DeleteAsync(pricingOverride.Id, ct);
        Assert.Equal(0.04m, (await service.ResolveUnitPriceAsync("acme", "pic", PricingUnits.PerImage, ct))!.Price);
    }

    [Fact]
    public async Task LegacyEmbeddingOverrideRowsStillPriceEmbeddings()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        // A row stored before overrides were generalised: no kind, no unit prices, no note.
        await store.UpsertAsync(new EmbeddingPricingOverride(Guid.NewGuid(), "acme", "e1", 0.3m, "USD", DateTimeOffset.UtcNow, "admin"), ct);

        var resolution = await service.ResolveAsync("acme", "e1", ct);

        Assert.Equal(PricingSources.Override, resolution!.Source);
        Assert.Equal(0.3m, resolution.Pricing.PricePer1MInput);
        Assert.Equal(0m, resolution.Pricing.PricePer1MOutput);
    }

    [Fact]
    public async Task ResolveTablesIgnoresOverridesSoTheScreenCanShowBothPrices()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, store) = Create();
        await store.UpsertAsync(Override("acme", "m1", 10m, 20m), ct);

        var tables = await service.ResolveTablesAsync("acme", ["m1"], ct);
        var effective = await service.ResolveManyAsync("acme", ["m1"], ct);

        Assert.Equal(1m, tables["m1"]!.Pricing.PricePer1MInput);
        Assert.Equal(PricingSources.Catalog, tables["m1"]!.Source);
        Assert.Equal(10m, effective["m1"]!.Pricing.PricePer1MInput);
    }

    [Fact]
    public async Task AgentRunCostUsesTheOverrideAndRevertRestoresTheTableCost()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var pricing = new PricingService([], catalog: Catalog(), overrides: store);
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with { ModelId = "m1" };
        registry.Register(agent);
        var runtime = CreateRuntime(registry, ledger, pricing);

        await RunOnceAsync(runtime, agent, ct);
        var pricingOverride = Override("acme", "m1", 10m, 20m);
        await store.UpsertAsync(pricingOverride, ct);
        await RunOnceAsync(runtime, agent, ct);
        await store.DeleteAsync(pricingOverride.Id, ct);
        await RunOnceAsync(runtime, agent, ct);

        var costs = (await ledger.ListAsync("tenant-1", cancellationToken: ct))
            .OrderBy(record => record.Timestamp).Select(record => record.Cost).ToArray();
        Assert.Equal([0.014m, 0.14m, 0.014m], costs);
    }

    [Fact]
    public async Task AddingAnOverridePricesAModelNoTableLists()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var pricing = new PricingService([], catalog: Catalog(), overrides: store);
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with { ModelId = "custom-model" };
        registry.Register(agent);

        await RunOnceAsync(CreateRuntime(registry, ledger, pricing), agent, ct);
        Assert.Null(Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: ct)).Cost);

        await store.UpsertAsync(Override("acme", "custom-model", 1m, 2m), ct);
        await RunOnceAsync(CreateRuntime(registry, ledger, pricing), agent, ct);

        var records = (await ledger.ListAsync("tenant-1", cancellationToken: ct)).OrderBy(record => record.Timestamp).ToArray();
        Assert.Null(records[0].Cost);
        Assert.Equal(0.014m, records[1].Cost);
    }

    private static InMemoryAgentRuntime CreateRuntime(InMemoryAgentRegistry registry, IEmbeddingUsageStore ledger, IPricingService pricing)
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Stream());
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("acme", new Uri("https://example.invalid"), "default-model"));
        return new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            pricingService: pricing);
    }

    private static async Task RunOnceAsync(InMemoryAgentRuntime runtime, AgentDefinition agent, CancellationToken cancellationToken)
        => await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
        yield return new ChatResponseUpdate
        {
            Contents = { new UsageContent(new UsageDetails { InputTokenCount = 10_000, OutputTokenCount = 2_000 }) }
        };
    }
}
