using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// <c>RerankModelId</c> selects the chat client that reranks, per tenant. An unavailable configured model keeps the fused
/// order (never the host default), with one warning per tenant and name.
/// </summary>
public sealed class RagRerankModelSelectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HybridSearchConfig ChatModelConfig = new()
    {
        RerankerEnabled = true,
        RerankerKind = RerankerKind.ChatModel,
        RerankModelId = "alt"
    };

    private sealed class CountingChatClient(string ranking) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, ranking)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }

    /// <summary>Per-tenant clients by name; a null name is the host default.</summary>
    internal sealed class FakeChatClientProvider : IChatClientProvider
    {
        public Dictionary<(string Tenant, string? Name), IChatClient> Clients { get; } = [];
        public HashSet<(string Tenant, string Name)> Disabled { get; } = [];
        public IChatClient? Default { get; init; }
        public List<string> Registered { get; init; } = [];

        public IChatClient? GetClient(string? name = null) => Default;

        public IReadOnlyList<string> GetRegisteredClientNames() => Registered;

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
        {
            if (name is not null && tenantId is not null && Disabled.Contains((tenantId, name)))
            {
                throw new ModuleNotEnabledException(name);
            }

            if (name is null)
            {
                return ValueTask.FromResult(Default);
            }

            return ValueTask.FromResult(
                Clients.TryGetValue((tenantId ?? string.Empty, name), out var client) ? client : null);
        }
    }

    private sealed class RecordingUsageRecorder : IModelCallUsageRecorder
    {
        public List<ModelCallAttribution?> Attributions { get; } = [];

        public ValueTask RecordAsync(
            EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage, CancellationToken cancellationToken = default)
        {
            Attributions.Add(ModelCallUsageScope.Current);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class WarningLoggerFactory : ILoggerFactory
    {
        public WarningLogger Logger { get; } = new();

        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => Logger;

        public void Dispose() { }
    }

    private static readonly IReadOnlyList<RankedResult> Candidates =
    [
        new("a", "alpha", 0.9, "vector"),
        new("b", "beta", 0.8, "vector")
    ];

    [Fact]
    public async Task CreateRerankerAsync_NamedModel_UsesTheNamedClientNotTheDefault()
    {
        var alt = new CountingChatClient("1,0");
        var host = new CountingChatClient("0,1");
        var provider = new FakeChatClientProvider { Default = host, Registered = ["alt"] };
        provider.Clients[("tenant-a", "alt")] = alt;
        var factory = new HybridRetrievalComponentFactory(provider);

        var reranker = await factory.CreateRerankerAsync(ChatModelConfig, "tenant-a", Ct);
        var reranked = await reranker!.RerankAsync("q", Candidates, Ct);

        Assert.IsType<ChatModelReranker>(reranker);
        Assert.Equal(1, alt.Calls);
        Assert.Equal(0, host.Calls);
        Assert.Equal(["b", "a"], reranked.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task CreateRerankerAsync_WithoutModelId_UsesTheHostDefault()
    {
        var host = new CountingChatClient("0,1");
        var provider = new FakeChatClientProvider { Default = host };
        var factory = new HybridRetrievalComponentFactory(provider);

        var reranker = await factory.CreateRerankerAsync(ChatModelConfig with { RerankModelId = null }, "tenant-a", Ct);
        await reranker!.RerankAsync("q", Candidates, Ct);

        Assert.Equal(1, host.Calls);
    }

    [Fact]
    public async Task CreateRerankerAsync_WithoutModelIdAndNoHostDefault_UsesTheTenantDefaultProvider()
    {
        var clients = new FakeChatClientProvider();
        clients.Clients[("tenant-a", "tenant-provider")] = new CountingChatClient("0:3,1:0");
        var factory = new HybridRetrievalComponentFactory(clients, defaultProvider: new FixedDefaultProvider("tenant-provider"));

        var reranker = await factory.CreateRerankerAsync(ChatModelConfig with { RerankModelId = null }, "tenant-a", Ct);

        Assert.IsType<ChatModelReranker>(reranker);
    }

    private sealed class FixedDefaultProvider(string name) : IDefaultAgentProviderResolver
    {
        public ValueTask<DefaultAgentProviderResolution?> ResolveAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<DefaultAgentProviderResolution?>(new DefaultAgentProviderResolution(name, name, "model", []));

        public ValueTask<IReadOnlyList<DefaultAgentProviderCandidate>> ExplainAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<DefaultAgentProviderCandidate>>([]);
    }

    [Fact]
    public async Task CreateRerankerAsync_DisabledOrUnregisteredModel_ReturnsNullAndWarnsOncePerTenantAndName()
    {
        var host = new CountingChatClient("0,1");
        var provider = new FakeChatClientProvider { Default = host };
        provider.Disabled.Add(("tenant-a", "alt"));
        var loggers = new WarningLoggerFactory();
        var factory = new HybridRetrievalComponentFactory(provider, loggers);

        Assert.Null(await factory.CreateRerankerAsync(ChatModelConfig, "tenant-a", Ct));
        Assert.Null(await factory.CreateRerankerAsync(ChatModelConfig, "tenant-a", Ct));
        Assert.Null(await factory.CreateRerankerAsync(ChatModelConfig, "tenant-b", Ct)); // unregistered for tenant-b
        Assert.Null(await factory.CreateRerankerAsync(ChatModelConfig, "tenant-b", Ct));

        Assert.Equal(0, host.Calls);
        Assert.Equal(2, loggers.Logger.Warnings.Count);
        Assert.Contains(loggers.Logger.Warnings, warning => warning.Contains("tenant-a", StringComparison.Ordinal));
        Assert.Contains(loggers.Logger.Warnings, warning => warning.Contains("tenant-b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateRerankerAsync_TwoTenantsWithDifferentClientsForTheSameName_EachGetTheirOwn()
    {
        var clientA = new CountingChatClient("0,1");
        var clientB = new CountingChatClient("1,0");
        var provider = new FakeChatClientProvider();
        provider.Clients[("tenant-a", "alt")] = clientA;
        provider.Clients[("tenant-b", "alt")] = clientB;
        var factory = new HybridRetrievalComponentFactory(provider);

        var rerankerA = await factory.CreateRerankerAsync(ChatModelConfig, "tenant-a", Ct);
        var rerankerB = await factory.CreateRerankerAsync(ChatModelConfig, "tenant-b", Ct);
        var orderA = await rerankerA!.RerankAsync("q", Candidates, Ct);
        var orderB = await rerankerB!.RerankAsync("q", Candidates, Ct);

        Assert.Equal((1, 1), (clientA.Calls, clientB.Calls));
        Assert.Equal("a", orderA[0].Id);
        Assert.Equal("b", orderB[0].Id);
    }

    [Fact]
    public async Task CreateRerankerAsync_HeuristicIgnoresTheModelId()
    {
        var factory = new HybridRetrievalComponentFactory(new FakeChatClientProvider());

        var reranker = await factory.CreateRerankerAsync(
            new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, RerankModelId = "nothing" },
            "tenant-a",
            Ct);

        Assert.IsType<HeuristicReranker>(reranker);
    }

    [Fact]
    public async Task CreateRerankerAsync_WithACapturedClientAndANamedModel_DoesNotSubstituteTheCapturedClient()
    {
        var captured = new CountingChatClient("0,1");
        var factory = new HybridRetrievalComponentFactory(captured);

        Assert.Null(await factory.CreateRerankerAsync(ChatModelConfig, "tenant-a", Ct));
        Assert.NotNull(await factory.CreateRerankerAsync(ChatModelConfig with { RerankModelId = null }, "tenant-a", Ct));
    }

    private sealed record SearchFixture(DefaultRagManagementService Service, RagCollectionRecord Collection);

    private static async Task<SearchFixture> SearchFixtureAsync(
        string tenantId,
        FakeChatClientProvider provider,
        IModelCallUsageRecorder? recorder)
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
            HybridConfig = ChatModelConfig with { KeywordEnabled = true },
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: Ct);
        var documentId = Guid.CreateVersion7().ToString();
        VectorSearchResult Result(string content, double score, int chunk) => new(
            Guid.CreateVersion7().ToString(),
            score,
            new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = content,
                [RagMetadataKeys.DocumentId] = documentId,
                [RagMetadataKeys.ChunkIndex] = chunk
            });
        var vectors = new TestVectorStore { SearchResults = [Result("alpha", 0.9, 0), Result("beta", 0.8, 1)] };
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: new FakeGraphDocumentStore(),
            keywordBackend: new EmptyKeywordBackend(),
            hybridComponentFactory: new HybridRetrievalComponentFactory(provider, usageRecorder: recorder),
            chatClientProvider: provider);
        return new SearchFixture(service, collection);
    }

    private sealed class EmptyKeywordBackend : IKeywordRetrievalBackend
    {
        public bool IsDurable => true;

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    [Fact]
    public async Task Search_RerankerUsageIsAttributedToTheSearchingTenantAndCollection()
    {
        var alt = new CountingChatClient("1,0");
        var provider = new FakeChatClientProvider { Default = new CountingChatClient("0,1") };
        provider.Clients[("tenant-a", "alt")] = alt;
        var recorder = new RecordingUsageRecorder();
        var fixture = await SearchFixtureAsync("tenant-a", provider, recorder);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "query", 2, Ct);

        Assert.Equal(["beta", "alpha"], results.Select(result => result.Content).ToArray());
        Assert.Equal(1, alt.Calls);
        var attribution = Assert.Single(recorder.Attributions);
        Assert.Equal("tenant-a", attribution!.TenantId);
        Assert.Equal("Docs", attribution.Collection);
    }

    [Fact]
    public async Task Search_WhenTheNamedModelIsDisabledForTheTenant_ReturnsTheFusedOrderAndNeverUsesTheHostDefault()
    {
        var host = new CountingChatClient("1,0");
        var provider = new FakeChatClientProvider { Default = host };
        provider.Disabled.Add(("tenant-a", "alt"));
        var fixture = await SearchFixtureAsync("tenant-a", provider, recorder: null);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "query", 2, Ct);

        Assert.Equal(["alpha", "beta"], results.Select(result => result.Content).ToArray());
        Assert.Equal(0, host.Calls);
    }

    [Fact]
    public async Task CreateCollection_WithAnUnknownRerankModelId_IsRefusedListingTheRegisteredNames()
    {
        var provider = new FakeChatClientProvider { Registered = ["openai", "anthropic"] };
        var fixture = await SearchFixtureAsync("tenant-a", provider, recorder: null);

        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await fixture.Service.CreateCollectionAsync(
                "tenant-a",
                new SaveRagCollectionCommand("New", null, 2, HybridSearch: ChatModelConfig),
                Ct));

        Assert.Contains("'alt'", exception.Message);
        Assert.Contains("openai, anthropic", exception.Message);
    }

    [Fact]
    public async Task CreateCollection_WithAKnownOrIgnoredRerankModelId_Succeeds()
    {
        var provider = new FakeChatClientProvider { Registered = ["alt"] };
        var fixture = await SearchFixtureAsync("tenant-a", provider, recorder: null);

        await fixture.Service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Known", null, 2, HybridSearch: ChatModelConfig with { RerankModelId = "ALT" }), Ct);
        await fixture.Service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand(
                "Heuristic", null, 2,
                HybridSearch: new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, RerankModelId = "unknown" }),
            Ct);
    }

    [Fact]
    public void Validate_SkipsTheCheckWhenNoProviderIsAvailable()
    {
        Assert.Null(RerankModelValidation.Validate(ChatModelConfig, null));
    }
}
