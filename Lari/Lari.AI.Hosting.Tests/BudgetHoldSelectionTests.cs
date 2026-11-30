using Lari.AI.Hosting;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>Where the budget holds of calls in flight live is selected from the persistence provider and <c>Lari:Billing:Holds:Mode</c>.</summary>
public sealed class BudgetHoldSelectionTests
{
    private sealed class FakeDurableStore : IBudgetReservationStore
    {
        private readonly InMemoryBudgetReservationStore _inner = new();

        public ValueTask<BudgetHoldResult> TryHoldAsync(BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken = default)
            => _inner.TryHoldAsync(hold, constraints, mode, minimum, cancellationToken);

        public ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default) => _inner.ReleaseAsync(tenantId, holdId, cancellationToken);

        public ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => _inner.ExtendAsync(tenantId, holdId, expiresAt, cancellationToken);

        public ValueTask<decimal> SumLiveAsync(string tenantId, string? userId, string? agentId, BudgetHoldUnit unit, string currency, DateTimeOffset now, CancellationToken cancellationToken = default)
            => _inner.SumLiveAsync(tenantId, userId, agentId, unit, currency, now, cancellationToken);

        public ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => _inner.ListLiveAsync(tenantId, now, cancellationToken);
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build();

    [Fact]
    public void WithoutADurableProvider_TheHoldsStayInTheProcess()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetReservationStore, InMemoryBudgetReservationStore>();

        services.AddLariApiBudgetHolds(Configuration());

        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryBudgetReservationStore>(provider.GetRequiredService<IBudgetReservationStore>());
    }

    [Fact]
    public void WithADurableProvider_TheDurableStoreIsKeptBehindTheFailoverWrapper()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetReservationStore, FakeDurableStore>();

        services.AddLariApiBudgetHolds(Configuration(("ConnectionStrings:Mongo", "mongodb://localhost")));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<FailoverBudgetReservationStore>(provider.GetRequiredService<IBudgetReservationStore>());
        Assert.IsType<FakeDurableStore>(provider.GetRequiredKeyedService<IBudgetReservationStore>(BudgetHoldSelection.SharedKey));
        Assert.Equal(5_000, provider.GetRequiredService<BudgetHoldStoreSettings>().MaxPerTenant);
    }

    [Fact]
    public void AutoModeWithAProviderAndRedis_PutsTheRedisLayerInFrontOfTheDurableStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetReservationStore, FakeDurableStore>();

        services.AddLariApiBudgetHolds(Configuration(("ConnectionStrings:Mongo", "mongodb://localhost"), ("ConnectionStrings:Redis", "127.0.0.1:1,abortConnect=false,connectTimeout=100")));

        // The durable store sits behind the layer, the layer serves the shared slot, the mirror and the reconciler run as hosted services.
        Assert.Contains(services, d => d.IsKeyedService && Equals(d.ServiceKey, Lari.AI.Distribution.Redis.DependencyInjection.LariRedisBudgetHoldExtensions.DurableKey));
        Assert.Contains(services, d => d.ServiceType == typeof(Lari.AI.Distribution.Redis.Billing.RedisFrontedBudgetReservationStore));
        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)));
        Assert.Contains(services, d => d.IsKeyedService && Equals(d.ServiceKey, BudgetHoldSelection.SharedKey));
        using var provider = services.BuildServiceProvider();
        Assert.IsType<FailoverBudgetReservationStore>(provider.GetRequiredService<IBudgetReservationStore>());
        Assert.IsType<Lari.AI.Distribution.Redis.Billing.RedisFrontedBudgetReservationStore>(
            provider.GetRequiredKeyedService<IBudgetReservationStore>(BudgetHoldSelection.SharedKey));
    }

    [Fact]
    public void ExplicitLocalMode_KeepsTheHoldsInTheProcessEvenWithAProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetReservationStore, FakeDurableStore>();

        services.AddLariApiBudgetHolds(Configuration(("ConnectionStrings:Mongo", "mongodb://localhost"), ("Lari:Billing:Holds:Mode", "local")));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryBudgetReservationStore>(provider.GetRequiredService<IBudgetReservationStore>());
    }

    [Fact]
    public void ExplicitRedisModeWithoutRedis_FailsTheStartNamingBothKeys()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetReservationStore, FakeDurableStore>();

        var failure = Assert.Throws<InvalidOperationException>(() => services.AddLariApiBudgetHolds(
            Configuration(("ConnectionStrings:Mongo", "mongodb://localhost"), ("Lari:Billing:Holds:Mode", "redis"))));

        Assert.Contains("Lari:Persistence:Provider", failure.Message);
        Assert.Contains("ConnectionStrings:Redis", failure.Message);
    }

    [Fact]
    public void AHoldOptionOutOfRange_FailsTheStartWithTheKey()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariApiBudgetHolds(
            Configuration(("Lari:Billing:Holds:Ttl", "00:00:05"))));

        Assert.Contains("Lari:Billing:Holds:Ttl", failure.Message);
    }
}
