using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>Price resolution order: operator override or live provider price, then bundled catalog, then unknown.</summary>
public sealed class PricingCatalogPrecedenceTests
{
    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "aliases": ["acme-chat"], "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "m1", "displayName": "M1", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 2 }, "sourceUrl": "https://example.com" },
            { "id": "m2", "displayName": "M2", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 3, "per_1m_output_tokens": 4 }, "sourceUrl": "https://example.com" },
            { "id": "e1", "displayName": "E1", "kind": "embedding", "status": "verified",
              "prices": { "per_1m_input_tokens": 0.05 }, "sourceUrl": "https://example.com" },
            { "id": "hidden", "displayName": "Hidden", "kind": "chat", "status": "unverified",
              "unverifiedReason": "not published", "prices": {} }
          ]
        }
        """)]);

    [Fact]
    public async Task ProviderPriceBeatsTheCatalog()
    {
        var service = new PricingService([new Provider("acme", new ModelPricing("m1", 9, 9))], catalog: Catalog());

        var pricing = await service.GetPricingAsync("acme", "m1", TestContext.Current.CancellationToken);

        Assert.Equal(9m, pricing!.PricePer1MInput);
    }

    [Fact]
    public async Task ResolveReportsWhereThePriceCameFrom()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = new PricingService([new Provider("acme", new ModelPricing("m1", 9, 9))], catalog: Catalog());

        var fromProvider = await service.ResolveAsync("acme", "m1", cancellationToken);
        var fromCatalog = await service.ResolveAsync("acme", "m2", cancellationToken);

        Assert.Equal(PricingSources.Provider, fromProvider!.Source);
        Assert.Equal(9m, fromProvider.Pricing.PricePer1MInput);
        Assert.Equal(PricingSources.Catalog, fromCatalog!.Source);
        Assert.Equal(3m, fromCatalog.Pricing.PricePer1MInput);
        Assert.Null(await service.ResolveAsync("acme", "hidden", cancellationToken));
        Assert.Null(await new PricingService([new Provider("acme") { CatalogApplies = false }], catalog: Catalog())
            .ResolveAsync("acme", "m1", cancellationToken));
    }

    [Fact]
    public async Task ResolveManyReadsTheProviderTableOnceEvenWhenItIsUnreachable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var unreachable = new Provider("acme") { Throws = true };
        var service = new PricingService([unreachable], catalog: Catalog());

        var resolutions = await service.ResolveManyAsync("acme", ["m1", "m2", "hidden", "missing"], cancellationToken);

        Assert.Equal(1, unreachable.TableFetches);
        Assert.Equal(PricingSources.Catalog, resolutions["m1"]!.Source);
        Assert.Equal(3m, resolutions["M2"]!.Pricing.PricePer1MInput);
        Assert.Null(resolutions["hidden"]);
        Assert.Null(resolutions["missing"]);

        var reachable = new Provider("acme", new ModelPricing("m1", 9, 9));
        var mixed = await new PricingService([reachable], catalog: Catalog())
            .ResolveManyAsync("acme", ["m1", "m2"], cancellationToken);
        Assert.Equal(1, reachable.TableFetches);
        Assert.Equal(PricingSources.Provider, mixed["m1"]!.Source);
        Assert.Equal(PricingSources.Catalog, mixed["m2"]!.Source);
    }

    [Fact]
    public async Task CatalogFillsModelsTheProviderDoesNotList()
    {
        var service = new PricingService([new Provider("acme", new ModelPricing("m1", 9, 9))], catalog: Catalog());

        var pricing = await service.GetPricingAsync("acme", "m2", TestContext.Current.CancellationToken);

        Assert.Equal(3m, pricing!.PricePer1MInput);
        Assert.Equal(4m, pricing.PricePer1MOutput);
    }

    [Fact]
    public async Task CatalogServesProvidersWithoutAPricingProviderAndAliases()
    {
        var service = new PricingService([], catalog: Catalog());

        Assert.Equal(1m, (await service.GetPricingAsync("acme", "m1", TestContext.Current.CancellationToken))!.PricePer1MInput);
        Assert.Equal(1m, (await service.GetPricingAsync("ACME-CHAT", "M1", TestContext.Current.CancellationToken))!.PricePer1MInput);
    }

    [Theory]
    [InlineData("acme", "hidden")]
    [InlineData("acme", "missing")]
    [InlineData("other", "m1")]
    public async Task UnknownAndUnverifiedStayNullNeverZero(string provider, string model)
    {
        var service = new PricingService([], catalog: Catalog());

        Assert.Null(await service.GetPricingAsync(provider, model, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WithoutACatalogBehaviorIsUnchanged()
    {
        var service = new PricingService([new Provider("acme", new ModelPricing("m1", 9, 9))]);

        Assert.Null(await service.GetPricingAsync("acme", "m2", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProviderFailureFallsBackToTheCatalog()
    {
        var service = new PricingService([new Provider("acme") { Throws = true }], catalog: Catalog());

        var pricing = await service.GetPricingAsync("acme", "m1", TestContext.Current.CancellationToken);

        Assert.Equal(1m, pricing!.PricePer1MInput);
    }

    [Fact]
    public async Task RegionScopedProviderNeverInheritsTheBaselineCatalog()
    {
        var scoped = new Provider("acme") { CatalogApplies = false };
        var service = new PricingService([scoped], catalog: Catalog());

        Assert.Null(await service.GetPricingAsync("acme", "m1", TestContext.Current.CancellationToken));
        // Resolving through an alias must apply the same rule.
        Assert.Null(await service.GetPricingAsync("acme-chat", "m1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EmbeddingPriceComesFromTheCatalogAfterOperatorOverrides()
    {
        var catalogOnly = new DefaultEmbeddingPricingService(livePricing: new PricingService([], catalog: Catalog()));
        Assert.Equal(0.05m, (await catalogOnly.GetPricingAsync("acme", "e1", TestContext.Current.CancellationToken))!.PricePer1M);
        Assert.Null(await catalogOnly.GetPricingAsync("acme", "unknown-embedding", TestContext.Current.CancellationToken));

        var overrideStore = new Lari.AI.Runtime.Billing.Infrastructure.InMemory.InMemoryEmbeddingPricingOverrideStore(
            [new EmbeddingPricingOverride(Guid.NewGuid(), "acme", "e1", 0.5m, "USD", DateTimeOffset.UtcNow, "test")]);
        var layered = new PersistedEmbeddingPricingService(catalogOnly, overrideStore);

        Assert.Equal(0.5m, (await layered.GetPricingAsync("acme", "e1", TestContext.Current.CancellationToken))!.PricePer1M);
    }

    [Fact]
    public async Task AnEmbeddingOverrideSavedUnderAnAliasAppliesToTheCatalogKeyAndBack()
    {
        var token = TestContext.Current.CancellationToken;
        var inner = new DefaultEmbeddingPricingService(livePricing: new PricingService([], catalog: Catalog()));
        var store = new Lari.AI.Runtime.Billing.Infrastructure.InMemory.InMemoryEmbeddingPricingOverrideStore(
            [new EmbeddingPricingOverride(Guid.NewGuid(), "acme-chat", "e1", 0.5m, "USD", DateTimeOffset.UtcNow, "test")]);

        var withCatalog = new PersistedEmbeddingPricingService(inner, store, Catalog());
        Assert.Equal(0.5m, (await withCatalog.GetPricingAsync("acme", "e1", token))!.PricePer1M);
        Assert.Equal(0.5m, (await withCatalog.GetPricingAsync("ACME-CHAT", "e1", token))!.PricePer1M);

        // Without the catalog only equal names match, as before.
        var withoutCatalog = new PersistedEmbeddingPricingService(inner, store);
        Assert.Equal(0.05m, (await withoutCatalog.GetPricingAsync("acme", "e1", token))!.PricePer1M);
    }

    [Fact]
    public async Task ContainerRegistersTheEmbeddedCatalogAsTheDefaultSource()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariCorePricingServices();
        await using var provider = services.BuildServiceProvider();

        var pricing = provider.GetRequiredService<Lari.AI.Core.Billing.Ports.IPricingService>();
        var sonnet = await pricing.GetPricingAsync("anthropic", "claude-sonnet-5-5", TestContext.Current.CancellationToken);

        Assert.Equal(2m, sonnet!.PricePer1MInput);
        Assert.Null(await pricing.GetPricingAsync("anthropic", "claude-unreleased-9", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void StaleCatalogIsLoggedAsWarningAndFreshOneAsInformation()
    {
        var staleLogger = new CapturingLogger<PricingService>();
        _ = new PricingService([], catalog: Catalog(), billingOptions: new BillingOptions(CatalogStaleAfterDays: 1), logger: staleLogger);
        Assert.Contains(staleLogger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("days old"));

        var freshLogger = new CapturingLogger<PricingService>();
        _ = new PricingService([], catalog: Catalog(), billingOptions: new BillingOptions(CatalogStaleAfterDays: 100_000), logger: freshLogger);
        Assert.DoesNotContain(freshLogger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(freshLogger.Entries, entry => entry.Level == LogLevel.Information);
    }

    [Theory]
    [InlineData(null, 120)]
    [InlineData("30", 30)]
    [InlineData("0", 120)]
    [InlineData("abc", 120)]
    public void StaleThresholdIsConfigurable(string? value, int expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(value is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?> { ["Lari:Billing:CatalogStaleAfterDays"] = value })
            .Build();

        Assert.Equal(expected, BillingOptions.FromConfiguration(configuration).CatalogStaleAfterDays);
    }

    private sealed class Provider(string name, params ModelPricing[] pricing) : IPricingProvider, IPricingCatalogScope
    {
        public string ProviderName { get; } = name;
        public bool Throws { get; init; }
        public bool CatalogApplies { get; init; } = true;
        public bool CatalogPricesApply => CatalogApplies;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing.FirstOrDefault(p => p.ModelName == modelId));

        public int TableFetches { get; private set; }

        private bool CountFetch()
        {
            TableFetches++;
            return true;
        }

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
            => CountFetch() && Throws ? throw new InvalidOperationException("outage") : Task.FromResult<IEnumerable<ModelPricing>>(pricing);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
