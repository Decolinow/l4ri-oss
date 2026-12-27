using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The explained test search, the default search rule of a tenant and the low-text warning.</summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class RagSearchExplainedTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Explained_FollowsTheAgentRule_AndSaysWhereEachResultCameFrom()
    {
        var policy = RagPolicy.CreateDefault(Tenant, "support") with
        {
            HybridSearch = new HybridSearchConfig { MaxResults = 1, HyDEEnabled = true }
        };
        var agent = AgentDefinitions.CreateDefault(name: "support", description: "test", ragPolicyId: policy.Id) with { TenantId = Tenant };
        var (service, collectionId) = await CreateAsync(null, policy, agent);

        var outcome = await service.SearchExplainedAsync(collectionId, Tenant, "access review", 5, agent.Id, cancellationToken: Ct);

        Assert.Equal(RagSearchConfigOrigin.Agent, outcome.Settings.Origin);
        Assert.Equal("support", outcome.Settings.PolicyName);
        Assert.False(outcome.Settings.HyDEAvailable);
        Assert.Contains("hyde:unavailable", outcome.Summary.Degradations);
        var result = Assert.Single(outcome.Results);
        var source = Assert.Single(result.Sources);
        Assert.Equal(("vector", 1), (source.Source, source.Rank));
        Assert.NotNull(result.VectorScore);
        Assert.Null(result.RerankScore);
    }

    [Theory]
    [InlineData(false, RagSearchConfigOrigin.TenantDefault)]
    [InlineData(true, RagSearchConfigOrigin.Collection)]
    public async Task Settings_TheTunedCollectionComesBeforeTheTenantDefault(bool tuned, string origin)
    {
        var policy = RagPolicy.CreateDefault(Tenant, "organization") with { IsTenantDefault = true };
        var (service, collectionId) = await CreateAsync(tuned ? new HybridSearchConfig() : null, policy, null);

        var settings = await service.GetSearchSettingsAsync(collectionId, Tenant, cancellationToken: Ct);

        Assert.Equal(origin, settings.Origin);
    }

    [Theory]
    [InlineData("application/pdf", 200_000, "x", "low_text")]
    [InlineData("application/pdf", 1_000, "x", null)]
    [InlineData("text/plain", 200_000, "x", null)]
    public void LowText_IsFlaggedOnlyForALargePdfWithAlmostNoText(string contentType, long bytes, string content, string? expected)
    {
        var now = DateTimeOffset.UtcNow;
        var document = new RagDocumentRecord(
            Guid.NewGuid(), Tenant, Guid.NewGuid(), "t", string.Empty, [], 3, "a.pdf", contentType, content,
            RagDocumentStatus.Ready, [], null, now, now)
        { FileSizeBytes = bytes };

        Assert.Equal(expected, RagIngestionRunner.LowTextWarningFor(document));
    }

    private static async Task<(DefaultRagManagementService Service, Guid CollectionId)> CreateAsync(
        HybridSearchConfig? config, RagPolicy policy, AgentDefinition? agent)
    {
        var catalog = new InMemoryRagCatalogStore();
        var now = DateTimeOffset.UtcNow;
        var collectionId = Guid.CreateVersion7();
        await catalog.UpsertCollectionAsync(new RagCollectionRecord
        {
            Id = collectionId,
            TenantId = Tenant,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "docs-tenant-a",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            HybridConfig = config,
            CreatedAt = now,
            UpdatedAt = now
        }, Ct);
        var policies = new InMemoryRagPolicyStore();
        await policies.UpsertAsync(policy, Ct);
        var agents = new InMemoryAgentRegistry();
        if (agent is not null)
        {
            agents.Register(agent);
        }

        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult("p1", 0.9, new Dictionary<string, object>
                {
                    [RagMetadataKeys.Content] = "access review",
                    [RagMetadataKeys.DocumentId] = "11111111-1111-1111-1111-111111111111",
                    [RagMetadataKeys.ChunkIndex] = 0
                })
            ]
        };
        var resolver = new DefaultRagSearchConfigResolver(
            new ModuleDerivedSearchConfigProvider(new InMemoryModuleRegistry([]), new InMemoryModuleEnablementStore()),
            catalog,
            policies,
            agents);
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            configResolver: resolver);
        return (service, collectionId);
    }
}
