using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class InMemoryMemoryDefaultsExtensionsTests
{
    [Fact]
    public void RegistersGenericMemoryAndRetrievalDefaults()
    {
        var services = new ServiceCollection();
        services.AddLariInMemoryMemoryDefaults();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<InMemoryRagPolicyStore>(provider.GetRequiredService<IRagPolicyStore>());
        Assert.IsType<InMemoryMemoryPolicyTemplateStore>(provider.GetRequiredService<IMemoryPolicyTemplateStore>());
        Assert.IsType<InMemoryMemoryRankingPolicyStore>(provider.GetRequiredService<IMemoryRankingPolicyStore>());
        Assert.IsType<InMemoryGraphDocumentStore>(provider.GetRequiredService<IGraphDocumentStore>());
        Assert.IsType<InMemoryKeywordRetrievalBackend>(provider.GetRequiredService<IKeywordRetrievalBackend>());
        Assert.IsType<InMemoryRagImportSettingsStore>(provider.GetRequiredService<IRagImportSettingsStore>());
    }

    [Fact]
    public void AddsFullTextBackendWithoutReplacingOtherBackends()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMemoryBackend>(new TestMemoryBackend());
        services.AddLariInMemoryFullTextMemoryBackend();

        using var provider = services.BuildServiceProvider();

        var backends = provider.GetServices<IMemoryBackend>().ToArray();
        Assert.Collection(
            backends,
            backend => Assert.IsType<TestMemoryBackend>(backend),
            backend => Assert.IsType<InMemoryFullTextMemoryBackend>(backend));
    }

    [Fact]
    public void AddsKeywordDefaultAlongsideHostBackend()
    {
        var hostBackend = Mock.Of<IKeywordRetrievalBackend>();
        var services = new ServiceCollection();
        services.AddSingleton<IKeywordRetrievalBackend>(hostBackend);
        services.AddLariInMemoryMemoryDefaults();

        using var provider = services.BuildServiceProvider();

        var backends = provider.GetServices<IKeywordRetrievalBackend>().ToArray();
        Assert.Collection(
            backends,
            backend => Assert.Same(hostBackend, backend),
            backend => Assert.IsType<InMemoryKeywordRetrievalBackend>(backend));
    }

    private sealed class TestMemoryBackend : IMemoryBackend
    {
        public string BackendName => "test";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(
            Lari.AI.Core.Memory.Domain.UserMemory memory,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<Lari.AI.Core.Memory.Domain.MemorySearchResult>> SearchAsync(
            string tenantId,
            string userId,
            string query,
            string? sessionId,
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Lari.AI.Core.Memory.Domain.MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(
            string tenantId,
            string userId,
            string memoryId,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
