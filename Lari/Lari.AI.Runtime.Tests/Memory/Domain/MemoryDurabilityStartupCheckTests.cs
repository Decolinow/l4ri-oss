using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryDurabilityStartupCheckTests
{
    private sealed class DurableBackend : IMemoryBackend, IDurableMemoryComponent
    {
        public string BackendName => "fulltext";
        public string DurableComponentName => "Test durable memory";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;
        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);
        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<UserMemory?> GetAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default) => Task.FromResult<UserMemory?>(null);
        public Task<bool?> ExistsAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);
    }

    private static MemoryDurabilityStartupCheck Check(bool durable, IMemoryAuditStore audit, string? requireDurable = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(requireDurable is null ? [] : new Dictionary<string, string?> { [MemoryAuditOptions.RequireDurableKey] = requireDurable })
            .Build();
        var services = new ServiceCollection();
        if (durable)
        {
            services.AddSingleton<IMemoryBackend, DurableBackend>();
        }

        services.AddSingleton(audit);
        services.AddLariMemoryAuditCheck(configuration);
        return services.BuildServiceProvider().GetServices<IHostedService>().OfType<MemoryDurabilityStartupCheck>().Single();
    }

    [Fact]
    public async Task DurableComponentWithInMemoryAudit_RefusesToStart_NamingBoth()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Check(true, new InMemoryMemoryAuditStore()).StartAsync(CancellationToken.None));

        Assert.Contains("Test durable memory", exception.Message);
        Assert.Contains("in-memory", exception.Message);
        Assert.Contains("Lari:Persistence:Provider", exception.Message);
        Assert.Contains("Memory:Audit:RequireDurable", exception.Message);
    }

    [Fact]
    public async Task OptOut_StartsWithAWarningInstead()
        => await Check(true, new InMemoryMemoryAuditStore(), "false").StartAsync(CancellationToken.None);

    [Fact]
    public async Task DurableComponentWithDurableAudit_Starts()
        => await Check(true, Mock.Of<IMemoryAuditStore>()).StartAsync(CancellationToken.None);

    [Fact]
    public async Task InMemoryAuditWithoutDurableComponent_Starts()
        => await Check(false, new InMemoryMemoryAuditStore()).StartAsync(CancellationToken.None);

    [Fact]
    public void RequireDurable_DefaultsToTrue()
        => Assert.True(MemoryAuditOptions.FromConfiguration(new ConfigurationBuilder().Build()).RequireDurable);

    [Fact]
    public void Evaluate_WithoutAnAuditStore_IsFine()
        => Assert.Null(MemoryDurabilityStartupCheck.Evaluate(["x"], null));
}
