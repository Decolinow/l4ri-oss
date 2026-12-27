using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>A memory search hands an agent the cited passages of its own collections only.</summary>
public sealed class MemoryCitationScopeTests
{
    private static readonly Guid Allowed = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ReferencedChunk Chunk(string id, Guid? collectionId) => new(id, id, "doc", 0) { CollectionId = collectionId };

    private static async Task<IReadOnlyList<string>> CitedAsync(IAgentKnowledgeBaseResolver? resolver, bool asAgent = true)
    {
        var agent = AgentDefinitions.CreateDefault("reader", "Reads.") with { TenantId = "t" };
        var registry = new InMemoryAgentRegistry();
        await registry.RegisterAsync(agent, Ct);
        var service = new CompositeMemoryService(
            [new CitingBackend([Chunk("mine", Allowed), Chunk("theirs", Other), Chunk("unknown", null)])],
            agentRegistry: registry,
            knowledgeBases: resolver);

        var results = await service.SearchAsync("t", "u", "answers", null, 5, asAgent ? agent.Id : null, Ct);

        return Assert.Single(results).ReferencedChunks!.Select(chunk => chunk.ChunkId).ToArray();
    }

    private static IAgentKnowledgeBaseResolver Resolver()
    {
        var resolver = new Mock<IAgentKnowledgeBaseResolver>();
        resolver.Setup(r => r.CanAccessCollectionAsync(It.IsAny<AgentDefinition>(), Allowed, "t", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(true));
        return resolver.Object;
    }

    [Fact]
    public async Task AnAgent_GetsOnlyThePassagesOfItsCollections()
        => Assert.Equal(["mine"], await CitedAsync(Resolver()));

    [Fact]
    public async Task WithoutAnAgent_NoPassageIsReturned()
        => Assert.Empty(await CitedAsync(Resolver(), asAgent: false));

    [Fact]
    public async Task WithoutAWayToCheck_NoPassageIsReturned()
        => Assert.Empty(await CitedAsync(resolver: null));

    private sealed class CitingBackend(IReadOnlyList<ReferencedChunk> chunks) : IMemoryBackend
    {
        public string BackendName => "citing";

        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>(
                [new MemorySearchResult("m1", "Prefers concise answers.", 1, "s", "preference", 3, "r", DateTimeOffset.UtcNow) { ReferencedChunks = chunks }]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }
}
