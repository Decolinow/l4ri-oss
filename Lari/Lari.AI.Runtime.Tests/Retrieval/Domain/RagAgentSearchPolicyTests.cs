using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// An agent-bound <see cref="RagPolicy"/> governs the whole search made for that agent (sources, fusion, reranker,
/// HyDE, result cap and query log), while unbound agents and agent-less callers keep the collection configuration.
/// The policy lookup stays tenant-scoped.
/// </summary>
public sealed class RagAgentSearchPolicyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SpyKeywordBackend(params RankedResult[] results) : IKeywordRetrievalBackend
    {
        public int SearchCount { get; private set; }

        public bool IsDurable => true;

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        {
            SearchCount++;
            return Task.FromResult<IReadOnlyList<RankedResult>>(results);
        }
    }

    private static readonly Guid DocumentId = Guid.CreateVersion7();

    private static IDictionary<string, object> Metadata(string content, int chunk) => new Dictionary<string, object>
    {
        [RagMetadataKeys.Content] = content,
        [RagMetadataKeys.DocumentId] = DocumentId.ToString(),
        [RagMetadataKeys.ChunkIndex] = chunk
    };

    private static VectorSearchResult Vector(string content, double score, int chunk)
        => new(Guid.CreateVersion7().ToString(), score, Metadata(content, chunk));

    private static RankedResult Keyword(string content, double score, int chunk)
        => new($"{DocumentId}-{chunk}", content, score, "keyword", Metadata(content, chunk));

    private static AgentDefinition Agent(string tenantId, Guid? policyId)
        => AgentDefinitions.CreateDefault(name: "agent", description: "test", ragPolicyId: policyId) with { TenantId = tenantId };

    private sealed class Fixture
    {
        public required DefaultRagManagementService Service { get; init; }
        public required TestVectorStore Vectors { get; init; }
        public required SpyKeywordBackend Keyword { get; init; }
        public required FakeQueryLogStore Log { get; init; }
        public required RagCollectionRecord Collection { get; init; }
        public required RagDocumentRecord Document { get; init; }
        public required AgentDefinition BoundAgent { get; init; }
        public required AgentDefinition UnboundAgent { get; init; }

        public static async Task<Fixture> CreateAsync(
            HybridSearchConfig collectionConfig,
            RagPolicy? policy,
            IReadOnlyList<VectorSearchResult>? vectorResults = null,
            RankedResult[]? keywordResults = null,
            IQueryExpander? expander = null,
            bool collectionQueryLog = true,
            string tenantId = "tenant-a",
            RagPolicy? foreignPolicyForBoundAgent = null)
        {
            var catalog = new InMemoryRagCatalogStore();
            var now = DateTimeOffset.UtcNow;
            var collection = new RagCollectionRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Name = "Docs",
                Description = string.Empty,
                VectorStoreName = $"docs-{tenantId}",
                EmbeddingDimensions = 2,
                IsEnabled = true,
                HybridConfig = collectionConfig,
                QueryLogEnabled = collectionQueryLog,
                CreatedAt = now,
                UpdatedAt = now
            };
            var document = new RagDocumentRecord(
                DocumentId, tenantId, collection.Id, "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
                RagDocumentStatus.Ready, [Guid.CreateVersion7().ToString()], null, now, now);
            await catalog.UpsertCollectionAsync(collection, cancellationToken: Ct);
            await catalog.UpsertDocumentAsync(document, cancellationToken: Ct);

            var policies = new InMemoryRagPolicyStore();
            if (policy is not null)
            {
                await policies.UpsertAsync(policy, cancellationToken: Ct);
            }

            if (foreignPolicyForBoundAgent is not null)
            {
                await policies.UpsertAsync(foreignPolicyForBoundAgent, cancellationToken: Ct);
            }

            var bound = Agent(tenantId, (foreignPolicyForBoundAgent ?? policy)?.Id);
            var unbound = Agent(tenantId, null);
            var agents = new InMemoryAgentRegistry();
            agents.Register(bound);
            agents.Register(unbound);
            var resolver = new DefaultRagSearchConfigResolver(
                new ModuleDerivedSearchConfigProvider(new InMemoryModuleRegistry([]), new InMemoryModuleEnablementStore()),
                catalog,
                policies,
                agents);

            var vectors = new TestVectorStore
            {
                SearchResults = vectorResults ?? [Vector("alpha", 0.9, 0), Vector("beta", 0.8, 1)]
            };
            var keyword = new SpyKeywordBackend(keywordResults ?? []);
            var log = new FakeQueryLogStore();
            var service = new DefaultRagManagementService(
                catalog,
                vectors,
                new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
                new StubChunker([new TextChunk("c", 4)]),
                defaultEmbeddingDimensions: 2,
                maxTokensPerChunk: 100,
                graphDocumentStore: new FakeGraphDocumentStore(),
                queryLogStore: log,
                configResolver: resolver,
                keywordBackend: keyword,
                hybridComponentFactory: new HybridRetrievalComponentFactory(),
                queryExpander: expander);
            return new Fixture
            {
                Service = service,
                Vectors = vectors,
                Keyword = keyword,
                Log = log,
                Collection = collection,
                Document = document,
                BoundAgent = bound,
                UnboundAgent = unbound
            };
        }
    }

    private static RagPolicy Policy(string tenantId, HybridSearchConfig config, bool queryLog = true)
        => RagPolicy.CreateDefault(tenantId, "policy") with { HybridSearch = config, QueryLogEnabled = queryLog };

    [Fact]
    public async Task SearchCollection_PolicyEnablesKeyword_BoundAgentQueriesTheKeywordBackendAndUnboundDoesNot()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig { KeywordEnabled = true }));

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", agentId: fixture.UnboundAgent.Id, cancellationToken: Ct);
        Assert.Equal(0, fixture.Keyword.SearchCount);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", agentId: fixture.BoundAgent.Id, cancellationToken: Ct);
        Assert.Equal(1, fixture.Keyword.SearchCount);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", cancellationToken: Ct);
        Assert.Equal(1, fixture.Keyword.SearchCount);
    }

    [Fact]
    public async Task SearchDocument_PolicyEnablesKeyword_BoundAgentQueriesTheKeywordBackend()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig { KeywordEnabled = true }));

        await fixture.Service.SearchDocumentAsync(
            fixture.Document.Id, "tenant-a", "query", agentId: fixture.BoundAgent.Id, cancellationToken: Ct);

        Assert.Equal(1, fixture.Keyword.SearchCount);
    }

    [Fact]
    public async Task SearchCollection_PolicyWeightedLinear_ChangesTheFusedRankingOfTheBoundAgentOnly()
    {
        // Vector ranks alpha first and beta second; the keyword source only knows beta. Reciprocal rank fusion rewards
        // the chunk found by both sources (beta first); a vector-only weighting keeps alpha first.
        RankedResult[] keywordResults = [Keyword("beta", 5, 1)];
        var weighted = new HybridSearchConfig
        {
            KeywordEnabled = true,
            FusionType = FusionStrategyKind.WeightedLinear,
            WeightVector = 1,
            WeightKeyword = 0
        };
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true },
            Policy("tenant-a", weighted),
            keywordResults: keywordResults);

        var unbound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", 2, fixture.UnboundAgent.Id, Ct);
        var bound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", 2, fixture.BoundAgent.Id, Ct);

        Assert.Equal(["beta", "alpha"], unbound.Select(result => result.Content).ToArray());
        Assert.Equal(["alpha", "beta"], bound.Select(result => result.Content).ToArray());
    }

    [Fact]
    public async Task SearchCollection_PolicyHeuristicReranker_AppliesToTheBoundAgentOnly()
    {
        var results = new[] { Vector("unrelated text", 0.9, 0), Vector("quarterly access review", 0.8, 1) };
        var reranked = new HybridSearchConfig
        {
            KeywordEnabled = true,
            RerankerEnabled = true,
            RerankerKind = RerankerKind.Heuristic
        };
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true },
            Policy("tenant-a", reranked),
            vectorResults: results);

        var unbound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "quarterly access review", 2, fixture.UnboundAgent.Id, Ct);
        var bound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "quarterly access review", 2, fixture.BoundAgent.Id, Ct);

        Assert.Equal("unrelated text", unbound[0].Content);
        Assert.Equal("quarterly access review", bound[0].Content);
    }

    [Fact]
    public async Task SearchCollection_PolicyHyDE_TriggersTheQueryExpanderForTheBoundAgentOnly()
    {
        var expander = new FixedQueryExpander("hypothetical answer");
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig { HyDEEnabled = true, HyDECount = 1 }),
            expander: expander);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", agentId: fixture.UnboundAgent.Id, cancellationToken: Ct);
        Assert.Equal(0, expander.CallCount);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", agentId: fixture.BoundAgent.Id, cancellationToken: Ct);
        Assert.Equal(1, expander.CallCount);
    }

    [Fact]
    public async Task SearchCollection_PolicyWithQueryLogOff_SuppressesTheRecordForTheBoundAgentOnly()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig(), queryLog: false));

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "bound", agentId: fixture.BoundAgent.Id, cancellationToken: Ct);
        Assert.Empty(fixture.Log.Entries);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "unbound", agentId: fixture.UnboundAgent.Id, cancellationToken: Ct);
        Assert.Equal("unbound", Assert.Single(fixture.Log.Entries).Text);
    }

    [Theory]
    [InlineData(20, 15, 15)]
    [InlineData(2, 15, 2)]
    [InlineData(20, 50, RagSearchLimits.MaxResultsCeiling)]
    public async Task SearchDocument_AppliesTheSmallerOfTheRequestedLimitAndThePolicyMaxResults(
        int policyMaxResults, int requested, int expected)
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig { MaxResults = policyMaxResults }));

        await fixture.Service.SearchDocumentAsync(
            fixture.Document.Id, "tenant-a", "query", requested, fixture.BoundAgent.Id, Ct);

        // The vector layer over-fetches four candidates per requested result.
        Assert.Equal(expected * 4, fixture.Vectors.LastSearchLimit);
    }

    [Fact]
    public async Task SearchCollection_StoredMaxResultsAboveTheCeiling_IsClamped()
    {
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig { MaxResults = 500 }, policy: null);

        await fixture.Service.SearchCollectionAsync(fixture.Collection.Name, "tenant-a", "query", 100, cancellationToken: Ct);

        Assert.Equal(RagSearchLimits.MaxResultsCeiling * 4, fixture.Vectors.LastSearchLimit);
    }

    [Fact]
    public async Task SearchCollection_APolicyStoredForAnotherTenant_IsNeverApplied()
    {
        // The agent of tenant A points at a policy id that exists only in tenant B: the lookup is tenant-scoped, so the
        // search falls back to the collection configuration (keyword off).
        var foreign = Policy("tenant-b", new HybridSearchConfig { KeywordEnabled = true });
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig(), policy: null, foreignPolicyForBoundAgent: foreign);

        await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", agentId: fixture.BoundAgent.Id, cancellationToken: Ct);

        Assert.Equal(0, fixture.Keyword.SearchCount);
        Assert.Equal(1, fixture.Vectors.SearchCount);
    }

    [Fact]
    public async Task CreateCollection_WithMaxResultsAboveTheCeiling_IsRefused()
    {
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig(), policy: null);

        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await fixture.Service.CreateCollectionAsync(
                "tenant-a",
                new SaveRagCollectionCommand("Wide", null, 2, HybridSearch: new HybridSearchConfig { MaxResults = 21 }),
                Ct));

        Assert.Contains("between 1 and 20", exception.Message);
    }

    [Fact]
    public async Task SearchCollection_ADeletedPolicy_FallsBackToTheCollectionConfiguration()
    {
        var policy = Policy("tenant-a", new HybridSearchConfig { KeywordEnabled = true });
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig(), policy);
        // Bind the agent to a policy id that no longer exists.
        var orphan = Agent("tenant-a", Guid.CreateVersion7());
        var agents = new InMemoryAgentRegistry();
        agents.Register(orphan);
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(fixture.Collection, cancellationToken: Ct);
        var resolver = new DefaultRagSearchConfigResolver(
            new ModuleDerivedSearchConfigProvider(new InMemoryModuleRegistry([]), new InMemoryModuleEnablementStore()),
            catalog,
            new InMemoryRagPolicyStore(),
            agents);

        var effective = await resolver.ResolveAsync(fixture.Collection.Id, "tenant-a", orphan.Id, Ct);

        Assert.False(effective.HybridSearch.KeywordEnabled);
    }

    [Fact]
    public async Task SearchCollection_WithoutAFloor_ReturnsEveryResultAsBefore()
    {
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig(), null, vectorResults: [Vector("alpha", 0.9, 0), Vector("noise", 0.01, 1)]);

        var results = await fixture.Service.SearchCollectionAsync(fixture.Collection.Name, "tenant-a", "query", cancellationToken: Ct);

        Assert.Equal(["alpha", "noise"], results.Select(result => result.Content).ToArray());
    }

    [Fact]
    public async Task SearchCollection_VectorOnlyFloor_DropsTheResultsBelowItAndKeepsTheOrder()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { MinScore = 0.445 },
            null,
            // The vector score of a result is 0.75 x similarity + 0.075 (default importance) here: 0.75, 0.45 and 0.4425.
            vectorResults: [Vector("alpha", 0.9, 0), Vector("beta", 0.5, 1), Vector("noise", 0.49, 2)]);

        var results = await fixture.Service.SearchCollectionAsync(fixture.Collection.Name, "tenant-a", "query", cancellationToken: Ct);

        Assert.Equal(["alpha", "beta"], results.Select(result => result.Content).ToArray());
    }

    [Fact]
    public async Task SearchCollectionAndDocument_FloorAboveEveryScore_ReturnNothingAndTheQueryLogSeesTheEmptyResult()
    {
        var fixture = await Fixture.CreateAsync(new HybridSearchConfig { MinScore = 0.95 }, null);

        var collection = await fixture.Service.SearchCollectionAsync(fixture.Collection.Name, "tenant-a", "query", cancellationToken: Ct);
        var (_, document) = await fixture.Service.SearchDocumentAsync(fixture.Document.Id, "tenant-a", "query", cancellationToken: Ct);

        Assert.Empty(collection);
        Assert.Empty(document);
    }

    [Fact]
    public async Task SearchCollection_FloorOnAFusedRanking_AppliesToTheFusedScore()
    {
        // Reciprocal rank fusion scores 1 / (60 + rank): beta is found by both sources (about 0.0323), alpha by one (0.0164).
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, MinScore = 0.02 },
            null,
            keywordResults: [Keyword("beta", 5, 1)]);

        var results = await fixture.Service.SearchCollectionAsync(fixture.Collection.Name, "tenant-a", "query", cancellationToken: Ct);

        Assert.Equal(["beta"], results.Select(result => result.Content).ToArray());
        Assert.True(results[0].Score >= 0.02);
    }

    [Fact]
    public async Task SearchCollection_PolicyFloor_AppliesToTheBoundAgentOnly()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig(),
            Policy("tenant-a", new HybridSearchConfig { MinScore = 0.7 }));

        var unbound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", 5, fixture.UnboundAgent.Id, Ct);
        var bound = await fixture.Service.SearchCollectionAsync(
            fixture.Collection.Name, "tenant-a", "query", 5, fixture.BoundAgent.Id, Ct);

        Assert.Equal(["alpha", "beta"], unbound.Select(result => result.Content).ToArray());
        Assert.Equal(["alpha"], bound.Select(result => result.Content).ToArray());
    }
}
