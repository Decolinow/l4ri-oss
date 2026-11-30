using Lari.AI.Hosting;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>Where the counters of the saved long chat messages live is selected from the persistence provider and <c>Lari:Chat:QuotaStore</c>.</summary>
public sealed class LargeInputQuotaSelectionTests
{
    private sealed class FakeDurableQuotaStore : ILargeInputQuotaStore
    {
        public ValueTask<LargeInputQuotaResult> TryReserveAsync(string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(LargeInputQuotaResult.Allowed);

        public ValueTask ReleaseAsync(string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask SetSessionUsageAsync(string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build();

    private static ServiceCollection Services(bool withDurableStore)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAgentWorkspaceDirectory>(new LocalAgentWorkspaceDirectory(Path.Combine(Path.GetTempPath(), "l4ri-quota-selection")));
        if (withDurableStore) services.AddSingleton<ILargeInputQuotaStore, FakeDurableQuotaStore>();
        // What the agent execution runtime registers when no provider did.
        services.AddSingleton<ILargeInputQuotaStore>(sp => new LocalLargeInputQuotaStore(sp.GetRequiredService<IAgentWorkspaceDirectory>()));
        return services;
    }

    [Fact]
    public void WithoutADurableProvider_TheCountersStayInTheProcess()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAgentWorkspaceDirectory>(new LocalAgentWorkspaceDirectory(Path.Combine(Path.GetTempPath(), "l4ri-quota-selection")));
        services.AddSingleton<ILargeInputQuotaStore>(sp => new LocalLargeInputQuotaStore(sp.GetRequiredService<IAgentWorkspaceDirectory>()));

        services.AddLariApiLargeInputQuota(Configuration());

        using var provider = services.BuildServiceProvider();
        Assert.IsType<LocalLargeInputQuotaStore>(provider.GetRequiredService<ILargeInputQuotaStore>());
    }

    [Fact]
    public void WithADurableProvider_AutoUsesTheDurableStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAgentWorkspaceDirectory>(new LocalAgentWorkspaceDirectory(Path.Combine(Path.GetTempPath(), "l4ri-quota-selection")));
        services.AddSingleton<ILargeInputQuotaStore, FakeDurableQuotaStore>();

        services.AddLariApiLargeInputQuota(Configuration(("ConnectionStrings:Mongo", "mongodb://localhost")));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<FakeDurableQuotaStore>(provider.GetRequiredService<ILargeInputQuotaStore>());
    }

    [Fact]
    public void LocalOverridesTheDurableStore()
    {
        var services = Services(withDurableStore: true);

        services.AddLariApiLargeInputQuota(Configuration(("ConnectionStrings:Mongo", "mongodb://localhost"), ("Lari:Chat:QuotaStore", "local")));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<LocalLargeInputQuotaStore>(provider.GetRequiredService<ILargeInputQuotaStore>());
        Assert.Single(provider.GetServices<ILargeInputQuotaStore>());
    }

    [Fact]
    public void DurableWithoutADurableProvider_StopsTheHost()
    {
        var failure = Assert.Throws<InvalidOperationException>(
            () => Services(withDurableStore: false).AddLariApiLargeInputQuota(Configuration(("Lari:Chat:QuotaStore", "durable"))));

        Assert.Contains("Lari:Chat:QuotaStore", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueThatIsNotAMode_StopsTheHostNamingTheKey()
    {
        var failure = Assert.Throws<InvalidOperationException>(
            () => Services(withDurableStore: false).AddLariApiLargeInputQuota(Configuration(("Lari:Chat:QuotaStore", "redis"))));

        Assert.Contains("Lari:Chat:QuotaStore", failure.Message, StringComparison.Ordinal);
        Assert.Contains("redis", failure.Message, StringComparison.Ordinal);
    }
}
