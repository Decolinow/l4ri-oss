using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.RetrievalLab;

/// <summary>A query with graded relevance, keyed by <c>title#chunkIndex</c>.</summary>
/// <param name="Id">A short id.</param>
/// <param name="Query">The query text.</param>
/// <param name="Relevant">Relevant keys and their grade (2 answers the question, 1 is related).</param>
public sealed record LabQuery(string Id, string Query, IReadOnlyDictionary<string, int> Relevant);

/// <summary>A retrieval configuration of the comparison: the collection's search configuration and how slow the graph is.</summary>
/// <param name="Name">The label printed in the table.</param>
/// <param name="Search">The search configuration written to the collection.</param>
/// <param name="GraphDelay">A delay added to every graph search (zero: none).</param>
public sealed record LabConfig(string Name, HybridSearchConfig Search, TimeSpan GraphDelay);

/// <summary>What one configuration returned for one query.</summary>
/// <param name="Query">The query.</param>
/// <param name="Ranked">The chunk keys best first.</param>
/// <param name="Scores">The fused scores, in the same order.</param>
public sealed record QueryRun(LabQuery Query, IReadOnlyList<string> Ranked, IReadOnlyList<double> Scores)
{
    /// <summary>How long the search took.</summary>
    public TimeSpan Elapsed { get; init; }
}

/// <summary>The metrics of one configuration over all queries.</summary>
/// <param name="Config">The configuration.</param>
/// <param name="Runs">The per-query rankings.</param>
public sealed record ConfigResult(LabConfig Config, IReadOnlyList<QueryRun> Runs)
{
    /// <summary>Mean recall at 5.</summary>
    public double Recall5 => Runs.Average(run => RetrievalMetrics.RecallAtK(run.Ranked, run.Query.Relevant, 5));

    /// <summary>Mean reciprocal rank over the first 10.</summary>
    public double Mrr => Runs.Average(run => RetrievalMetrics.ReciprocalRank(run.Ranked, run.Query.Relevant, 10));

    /// <summary>Mean nDCG at 10.</summary>
    public double Ndcg10 => Runs.Average(run => RetrievalMetrics.NdcgAtK(run.Ranked, run.Query.Relevant, 10));

    /// <summary>Mean number of results a query returned (a relevance floor lowers it).</summary>
    public double MeanResults => Runs.Average(run => run.Ranked.Count);

    /// <summary>The nearest-rank percentile (from 1 to 100) of the search times, in milliseconds.</summary>
    public double LatencyMilliseconds(int percentile)
    {
        var sorted = Runs.Select(run => run.Elapsed.TotalMilliseconds).Order().ToList();
        return sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    /// <summary>The number of graph searches this configuration cut short at the graph budget (the query then used the other sources).</summary>
    public int GraphFallbacks { get; init; }

    /// <summary>The number of queries that returned nothing.</summary>
    public int EmptyQueries => Runs.Count(run => run.Ranked.Count == 0);
}

/// <summary>Where a result came from: the data a citation needs (see <see cref="RetrievalLab.CitationOf"/>).</summary>
/// <param name="Title">The document title.</param>
/// <param name="SectionPath">The heading path of the chunk (empty when the chunk has none).</param>
/// <param name="Pages">The page range (empty for a format without pages, such as Markdown).</param>
/// <param name="Characters">The character range in the extracted text (empty when not recorded).</param>
public sealed record LabCitation(string Title, string SectionPath, string Pages, string Characters);

/// <summary>Endpoints of the real backends, all from environment variables with no built-in default.</summary>
/// <param name="QdrantHost">Qdrant gRPC host (null: the in-memory vector store).</param>
/// <param name="QdrantPort">Qdrant gRPC port.</param>
/// <param name="QdrantHttps">Whether Qdrant uses TLS.</param>
/// <param name="Neo4jUri">The Bolt URI of Neo4j (null: the offline entity graph).</param>
/// <param name="Neo4jUser">The Neo4j user.</param>
/// <param name="Neo4jPassword">The Neo4j password (from an environment variable, never from a file).</param>
public sealed record RealBackends(string? QdrantHost, int QdrantPort, bool QdrantHttps, string? Neo4jUri, string Neo4jUser, string Neo4jPassword);

/// <summary>How a <see cref="RetrievalLab"/> is built.</summary>
public sealed record RetrievalLabOptions
{
    /// <summary>The folder of the documents (one chunk per document is expected, so a key is <c>title#0</c>).</summary>
    public required string KnowledgeBaseDirectory { get; init; }

    /// <summary>The entity lookup table (<c>entities.json</c>); used offline, and in real mode only when no chat client is given.</summary>
    public string? EntitiesPath { get; init; }

    /// <summary>A real chat client: entity extraction then asks the model (<c>ChatModelEntityExtractor</c>) instead of the lookup table.</summary>
    public IChatClient? ChatClient { get; init; }

    /// <summary>The embedding generator (null: <see cref="BagOfWordsEmbeddingGenerator"/>).</summary>
    public IEmbeddingGenerator<string, Embedding<float>>? EmbeddingGenerator { get; init; }

    /// <summary>Vector length of the collection.</summary>
    public int EmbeddingDimensions { get; init; } = BagOfWordsEmbeddingGenerator.Dimensions;

    /// <summary>Real backends (null: all in process).</summary>
    public RealBackends? Backends { get; init; }

    /// <summary>The collection name.</summary>
    public string CollectionName { get; init; } = "helios";

    /// <summary>
    /// Searches every configuration with HyDE on, the hypothetical answers written by <see cref="ChatClient"/> (one paid call per
    /// search). Needs a chat client. Run the lab with and without it on the same data to measure what HyDE changes.
    /// </summary>
    public bool Hyde { get; init; }

    /// <summary>
    /// Embeds documents and queries without saying which is which (<c>EmbeddingTask</c> is dropped). Run the lab with and without it on
    /// the same data, with a model that has separate roles, to measure what the query and document tasks change.
    /// </summary>
    public bool OmitEmbeddingTask { get; init; }
}

/// <summary>Passes texts to the inner generator without the options, so the model is not told whether a text is a query or a document.</summary>
public sealed class NoEmbeddingTaskGenerator(IEmbeddingGenerator<string, Embedding<float>> inner) : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var plain = options?.Clone();
        plain?.AdditionalProperties?.Remove(EmbeddingTask.OptionKey);
        return inner.GenerateAsync(values, plain, cancellationToken);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();
}

/// <summary>
/// The lab: one collection of the knowledge base, an entity graph beside it, and a way to run every query under a retrieval configuration and
/// score the rankings. Offline it uses the sample's lookup entity extractor and in-process graph; with real backends it uses Qdrant and Neo4j
/// registered through <c>AddLariQdrantVectorStore</c> and <c>AddLariNeo4jMemory</c> (code only here: not run).
/// </summary>
public sealed class RetrievalLab : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly string _collectionName;
    private bool _hyde;

    private RetrievalLab(ServiceProvider provider, SampleCollection collection, string collectionName, CapturingLogProvider logs, GraphLatency latency, IReadOnlyList<IngestedFile> ingested)
    {
        _provider = provider;
        Collection = collection;
        _collectionName = collectionName;
        Logs = logs;
        Latency = latency;
        Ingested = ingested;
    }

    /// <summary>The service provider of the in-memory host.</summary>
    public IServiceProvider Services => _provider;

    /// <summary>The collection that was searched.</summary>
    public SampleCollection Collection { get; }

    /// <summary>Warnings and errors the library logged.</summary>
    public CapturingLogProvider Logs { get; }

    /// <summary>The delay added to every graph search.</summary>
    public GraphLatency Latency { get; }

    /// <summary>The ingest result of each document.</summary>
    public IReadOnlyList<IngestedFile> Ingested { get; }

    /// <summary>The five configurations of the comparison, in table order.</summary>
    public static IReadOnlyList<LabConfig> Configurations { get; } =
    [
        new("vector only", new HybridSearchConfig { VectorEnabled = true, MaxResults = 10 }, TimeSpan.Zero),
        new("keyword + vector (RRF)", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, FusionType = FusionStrategyKind.ReciprocalRankFusion, MaxResults = 10 }, TimeSpan.Zero),
        new("keyword + vector (weighted)", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, FusionType = FusionStrategyKind.WeightedLinear, WeightVector = 0.6, WeightKeyword = 0.4, MaxResults = 10 }, TimeSpan.Zero),
        new("graph + vector (GraphVector)", new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, FusionType = FusionStrategyKind.GraphVector, MaxResults = 10 }, TimeSpan.Zero),
        new("GraphVector, graph slower than its budget", new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, FusionType = FusionStrategyKind.GraphVector, GraphTimeoutMilliseconds = 50, MaxResults = 10 }, TimeSpan.FromSeconds(5))
    ];

    /// <summary>The relevance floor used with vector-only search (the enriched vector score is between 0 and 1).</summary>
    public const double VectorFloor = 0.4;

    /// <summary>The relevance floor used with reciprocal rank fusion (<c>1 / (60 + rank)</c> summed over the two sources).</summary>
    public const double RrfFloor = 0.03;

    /// <summary>
    /// The configurations of the policy-options step: the same collection searched with options an agent's retrieval policy can set, a
    /// heuristic reranker and a relevance floor (<see cref="HybridSearchConfig.MinScore"/>), next to the vector-only and RRF baselines.
    /// </summary>
    public static IReadOnlyList<LabConfig> PolicyConfigurations { get; } =
    [
        new("RRF + heuristic reranker", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, FusionType = FusionStrategyKind.ReciprocalRankFusion, RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MaxResults = 10 }, TimeSpan.Zero),
        new("vector only, floor 0.4", new HybridSearchConfig { VectorEnabled = true, MinScore = VectorFloor, MaxResults = 10 }, TimeSpan.Zero),
        new("RRF, floor 0.03", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, FusionType = FusionStrategyKind.ReciprocalRankFusion, MinScore = RrfFloor, MaxResults = 10 }, TimeSpan.Zero)
    ];

    /// <summary>Builds the host, ingests the knowledge base and returns the lab.</summary>
    public static async Task<RetrievalLab> CreateAsync(RetrievalLabOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Hyde && options.ChatClient is null)
        {
            throw new ArgumentException("HyDE needs a chat client.", nameof(options));
        }

        IEntityExtractor extractor = options.ChatClient is not null
            ? new ChatModelEntityExtractor(options.ChatClient)
            : options.EntitiesPath is { } path && File.Exists(path)
                ? LookupEntityExtractor.FromFile(path)
                : new LookupEntityExtractor(LabData.Entities);
        var latency = new GraphLatency();
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var logs = new CapturingLogProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IEntityExtractor>(extractor);
        if (options.Hyde)
        {
            services.AddSingleton<IQueryExpander>(new HydeQueryExpander(options.ChatClient!));
        }

        if (options.Backends?.Neo4jUri is null)
        {
            // The in-process graph registers first so the host's in-memory defaults (which only add when missing) do not replace it.
            var graph = new InMemoryGraphDocumentStore();
            services.AddSingleton<IGraphDocumentStore>(graph);
            services.AddSingleton<IGraphRetrievalBackend>(new LatencyGraphBackend(new TitledGraphBackend(new GraphRetrievalBackend(graph), titles), latency, logs.CreateLogger("Lari.Samples.RetrievalLab.Graph")));
        }

        services.AddSingleton<ILoggerProvider>(logs);
        var embeddings = options.EmbeddingGenerator ?? new BagOfWordsEmbeddingGenerator();
        if (options.OmitEmbeddingTask)
        {
            embeddings = new NoEmbeddingTaskGenerator(embeddings);
        }

        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = embeddings,
            EmbeddingDimensions = options.EmbeddingDimensions
        });
        var extraModules = new List<string> { "in-memory-vector" };
        if (options.Backends is { } backends)
        {
            // Real backends register after the host so that they replace its in-memory vector store and graph store. Endpoints and the
            // password come only from the environment (see the guide); nothing here has a default.
            if (backends.QdrantHost is not null)
            {
                services.AddLariQdrantVectorStore(backends.QdrantHost, backends.QdrantPort, backends.QdrantHttps);
                extraModules.Add("qdrant");
            }

            if (backends.Neo4jUri is not null)
            {
                services.AddLariNeo4jMemory(backends.Neo4jUri, backends.Neo4jUser, backends.Neo4jPassword);
                extraModules.Add("neo4j");
            }
        }

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        try
        {
            await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, [.. extraModules]);
            var collection = await SampleIngest.CreateCollectionAsync(
                provider,
                options.CollectionName,
                "Synthetic knowledge base of a fictional organisation.",
                Configurations[0].Search,
                options.EmbeddingDimensions,
                cancellationToken: cancellationToken);
            var ingested = await SampleIngest.IngestAsync(
                provider,
                collection,
                SampleIngest.ReadFolder(options.KnowledgeBaseDirectory),
                new ChunkingOptions { Strategy = ChunkingStrategyKind.MarkdownAware, MaxTokensPerChunk = 400 },
                cancellationToken: cancellationToken);
            foreach (var file in ingested.Where(file => file.DocumentId is not null))
            {
                titles[file.DocumentId!.Value.ToString()] = Path.GetFileNameWithoutExtension(file.FileName);
            }

            return new RetrievalLab(provider, collection, options.CollectionName, logs, latency, ingested) { _hyde = options.Hyde };
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    /// <summary>Reads a queries file: an array of <c>{ id, query, relevant: { "title#chunk": grade } }</c>.</summary>
    public static IReadOnlyList<LabQuery> LoadQueries(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateArray().Select(item => new LabQuery(
            item.GetProperty("id").GetString() ?? string.Empty,
            item.GetProperty("query").GetString() ?? string.Empty,
            item.GetProperty("relevant").EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.GetInt32(), StringComparer.Ordinal))).ToList();
    }

    /// <summary>Writes <paramref name="config"/> to the collection and runs every query, returning the rankings.</summary>
    public async Task<ConfigResult> RunAsync(LabConfig config, IReadOnlyList<LabQuery> queries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(queries);
        var management = _provider.GetRequiredService<IRagManagementService>();
        await management.UpdateCollectionAsync(
            Collection.Id,
            SampleHostDefaults.TenantId,
            new SaveRagCollectionCommand(_collectionName, null, null, true, Search(config)),
            cancellationToken);
        Latency.Delay = config.GraphDelay;
        var cutBefore = Latency.Timeouts;
        try
        {
            var runs = new List<QueryRun>();
            foreach (var query in queries)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var results = await management.SearchCollectionAsync(
                    _collectionName, SampleHostDefaults.TenantId, query.Query, 10, cancellationToken: cancellationToken);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                runs.Add(new QueryRun(query, results.Select(Key).ToList(), results.Select(result => result.Score).ToList()) { Elapsed = elapsed });
            }

            return new ConfigResult(config, runs) { GraphFallbacks = Latency.Timeouts - cutBefore };
        }
        finally
        {
            Latency.Delay = TimeSpan.Zero;
        }
    }

    private HybridSearchConfig Search(LabConfig config) => _hyde ? config.Search with { HyDEEnabled = true } : config.Search;

    /// <summary>Writes <paramref name="config"/> to the collection and returns the raw results of one query, with their metadata.</summary>
    public async Task<IReadOnlyList<RagQueryResult>> SearchAsync(LabConfig config, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var management = _provider.GetRequiredService<IRagManagementService>();
        await management.UpdateCollectionAsync(
            Collection.Id,
            SampleHostDefaults.TenantId,
            new SaveRagCollectionCommand(_collectionName, null, null, true, Search(config)),
            cancellationToken);
        return await management.SearchCollectionAsync(_collectionName, SampleHostDefaults.TenantId, query, 10, cancellationToken: cancellationToken);
    }

    /// <summary>The citation data of a result: title, section path, pages and character range, as the chunker recorded them.</summary>
    public static LabCitation CitationOf(RagQueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var pageStart = Meta(result, RagMetadataKeys.PageStart);
        var pageEnd = Meta(result, RagMetadataKeys.PageEnd);
        var charStart = Meta(result, RagMetadataKeys.CharStart);
        var charEnd = Meta(result, RagMetadataKeys.CharEnd);
        return new LabCitation(
            Meta(result, RagMetadataKeys.Title),
            Meta(result, RagMetadataKeys.SectionPath),
            pageStart.Length == 0 ? string.Empty : pageEnd.Length == 0 || pageEnd == pageStart ? pageStart : $"{pageStart}-{pageEnd}",
            charStart.Length == 0 || charEnd.Length == 0 ? string.Empty : $"{charStart}-{charEnd}");
    }

    /// <summary>The key of a result:<c>title#chunkIndex</c>.</summary>
    public static string Key(RagQueryResult result)
        => $"{Meta(result, RagMetadataKeys.Title)}#{Meta(result, RagMetadataKeys.ChunkIndex)}";

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private static string Meta(RagQueryResult result, string key)
        => result.Metadata.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;
}
