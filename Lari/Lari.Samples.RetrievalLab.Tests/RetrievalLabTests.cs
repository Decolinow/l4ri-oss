using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.Samples.Common;
using Lari.Samples.RetrievalLab;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.RetrievalLab.Tests;

public sealed class RetrievalLabTests
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");

    private static RetrievalLabOptions Options() => new()
    {
        KnowledgeBaseDirectory = Path.Combine(Data, "kb"),
        EntitiesPath = Path.Combine(Data, "entities.json")
    };

    private static IReadOnlyList<LabQuery> Queries() => RetrievalLab.LoadQueries(Path.Combine(Data, "queries.json"));

    private static async Task<(int Exit, string Output)> RunAppAsync(string[] args, CancellationToken ct, Func<string, string?>? env = null)
    {
        var writer = new StringWriter();
        var exit = await RetrievalLabApp.RunAsync(args, writer, env ?? (_ => null), cancellationToken: ct);
        return (exit, writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task The_five_configurations_run_on_all_queries_and_two_runs_print_the_same_table()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await RunAppAsync([], ct);
        var second = await RunAppAsync([], ct);

        Assert.Equal(0, first.Exit);
        Assert.Contains("Indexed 40 documents, 40 chunks; 20 queries with graded relevance.", first.Output);
        foreach (var name in new[] { "vector only", "keyword + vector (RRF)", "keyword + vector (weighted)", "graph + vector (GraphVector)", "GraphVector, graph slower than its budget" })
        {
            Assert.Contains(name, first.Output);
        }

        Assert.Equal(first.Output, second.Output);
    }

    [Fact(Timeout = 120000)]
    public void Graph_vector_fusion_renormalises_the_weights_and_adds_the_agreement_bonus_on_a_hand_computed_query()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // Vector scores 0.9, 0.5, 0.1 normalise to 1.0, 0.5, 0.0. Graph scores 2 and 1 normalise to 1.0 and 0.0.
        // With weights 0.5 and 0.25 both sources are present, so the shares are 2/3 and 1/3.
        //   A (vector only)  = 1.0 * 2/3                   = 0.6667
        //   B (both)         = 0.5 * 2/3 + 1.0 * 1/3 + 0.10 = 0.7667
        //   C (vector last)  = 0.0
        //   D (graph last)   = 0.0, and it loses the tie to C because C has a vector rank.
        var fusion = new GraphVectorFusion(0.5, 0.25);
        var byStrategy = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new("A", "a", 0.9, "vector"), new("B", "b", 0.5, "vector"), new("C", "c", 0.1, "vector")],
            ["graph"] = [new("B", "b", 2, "graph"), new("D", "d", 1, "graph")]
        };

        var fused = fusion.Fuse(byStrategy, 10);

        Assert.Equal(["B", "A", "C", "D"], fused.Select(result => result.Id));
        Assert.Equal(0.5 * (2.0 / 3) + (1.0 / 3) + GraphVectorFusion.AgreementBonus, fused[0].Score, 6);
        Assert.Equal(2.0 / 3, fused[1].Score, 6);
        Assert.Equal(0.0, fused[2].Score, 6);
        Assert.Equal(0.10, GraphVectorFusion.AgreementBonus, 6);
    }

    [Fact(Timeout = 120000)]
    public void Graph_vector_fusion_with_an_empty_graph_equals_the_vector_ranking_at_full_scale()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fusion = new GraphVectorFusion(0.5, 0.25);
        var byStrategy = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new("A", "a", 0.9, "vector"), new("B", "b", 0.5, "vector"), new("C", "c", 0.1, "vector")],
            ["graph"] = []
        };

        var fused = fusion.Fuse(byStrategy, 10);

        Assert.Equal(["A", "B", "C"], fused.Select(result => result.Id));
        Assert.Equal(1.0, fused[0].Score, 6);
        Assert.Equal(0.5, fused[1].Score, 6);
    }

    [Fact(Timeout = 120000)]
    public async Task Timings_add_a_latency_table_with_the_graph_fallbacks()
    {
        using var output = new StringWriter();

        var exit = await RetrievalLabApp.RunAsync(["--timings", "--no-embedding-task"], output, _ => null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Contains("p95 ms", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Graph fallbacks", output.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task With_the_graph_slower_than_its_budget_the_result_equals_the_vector_ranking_and_each_cut_is_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);
        var queries = Queries();

        var vector = await lab.RunAsync(RetrievalLab.Configurations[0], queries, ct);
        var graph = await lab.RunAsync(RetrievalLab.Configurations[3], queries, ct);
        var slow = await lab.RunAsync(RetrievalLab.Configurations[4], queries, ct);

        Assert.True(slow.Runs.Zip(vector.Runs, (left, right) => left.Ranked.SequenceEqual(right.Ranked)).All(equal => equal));
        Assert.Equal(1.0, slow.Runs[0].Scores[0], 6);
        Assert.NotEqual(vector.Runs.Select(run => string.Join(',', run.Ranked)), graph.Runs.Select(run => string.Join(',', run.Ranked)));
        Assert.Equal(queries.Count, lab.Latency.Timeouts);
        Assert.Equal(queries.Count, lab.Logs.Lines.Count(line => line.Message.Contains("exceeded its latency budget", StringComparison.Ordinal)));
    }

    [Fact(Timeout = 120000)]
    public async Task A_graph_result_never_contains_a_chunk_of_another_collection_of_the_same_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);
        var other = await SampleIngest.CreateCollectionAsync(
            lab.Services, "other", hybridSearch: RetrievalLab.Configurations[3].Search, cancellationToken: ct);
        await SampleIngest.IngestAsync(
            lab.Services,
            other,
            [new SampleFile("Intruder.md", System.Text.Encoding.UTF8.GetBytes("# Intruder\n\nAtlas and Odette Vanterpool appear here, in another collection.\n"))],
            cancellationToken: ct);

        var result = await lab.RunAsync(RetrievalLab.Configurations[3], Queries(), ct);
        var inOther = await lab.Services.GetRequiredService<IRagManagementService>()
            .SearchCollectionAsync("other", "sample-tenant", "Atlas Odette Vanterpool", 5, cancellationToken: ct);

        Assert.DoesNotContain(result.Runs.SelectMany(run => run.Ranked), key => key.StartsWith("Intruder", StringComparison.Ordinal));
        Assert.Contains(inOther, item => RetrievalLab.Key(item) == "Intruder#0");
    }

    [Fact(Timeout = 120000)]
    public void The_metrics_reproduce_hand_computed_recall_mrr_and_ndcg_on_a_three_query_fixture()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var q1 = (Ranked: new[] { "a", "b", "c", "d", "e" }, Relevant: new Dictionary<string, int> { ["b"] = 2, ["e"] = 1 });
        var q2 = (Ranked: new[] { "x", "y", "z" }, Relevant: new Dictionary<string, int> { ["z"] = 1, ["w"] = 1 });
        var q3 = (Ranked: new[] { "p", "q" }, Relevant: new Dictionary<string, int> { ["p"] = 2 });

        // q1: both relevant found; first at rank 2; DCG = 2/log2(3) + 1/log2(6), ideal = 2/log2(2) + 1/log2(3).
        var ndcg1 = ((2 / Math.Log2(3)) + (1 / Math.Log2(6))) / (2 + (1 / Math.Log2(3)));
        // q2: one of two found at rank 3; DCG = 1/log2(4), ideal = 1 + 1/log2(3).
        var ndcg2 = (1 / Math.Log2(4)) / (1 + (1 / Math.Log2(3)));
        // q3: found at rank 1: ndcg 1.
        var queries = new[] { q1, q2, q3 };

        Assert.Equal((1.0 + 0.5 + 1.0) / 3, queries.Average(q => RetrievalMetrics.RecallAtK(q.Ranked, q.Relevant, 5)), 9);
        Assert.Equal((0.5 + (1.0 / 3) + 1.0) / 3, queries.Average(q => RetrievalMetrics.ReciprocalRank(q.Ranked, q.Relevant, 10)), 9);
        Assert.Equal((ndcg1 + ndcg2 + 1.0) / 3, queries.Average(q => RetrievalMetrics.NdcgAtK(q.Ranked, q.Relevant, 10)), 9);
        Assert.Equal(0.62666, ndcg1, 4);
        Assert.Equal(0.30657, ndcg2, 4);
        Assert.Equal(0.0, RetrievalMetrics.ReciprocalRank(["n"], new Dictionary<string, int> { ["r"] = 1 }, 5));
        Assert.Equal(1.0, RetrievalMetrics.NdcgAtK([], new Dictionary<string, int>(), 5));
        Assert.Equal(1.0, RetrievalMetrics.RecallAtK([], new Dictionary<string, int>(), 5));
        Assert.Equal(1.0, RetrievalMetrics.ReciprocalRank([], new Dictionary<string, int>(), 5));
        // A query nothing in the corpus answers scores 0 in every metric when the ranking returns something.
        Assert.Equal(0.0, RetrievalMetrics.NdcgAtK(["a"], new Dictionary<string, int>(), 5));
        Assert.Equal(0.0, RetrievalMetrics.RecallAtK(["a"], new Dictionary<string, int>(), 5));
        Assert.Equal(0.0, RetrievalMetrics.ReciprocalRank(["a"], new Dictionary<string, int> { ["x"] = 0 }, 5));
    }

    [Fact(Timeout = 120000)]
    public async Task The_lookup_extractor_finds_whole_words_and_aliases_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var extractor = new LookupEntityExtractor([("Atlas", "project", []), ("Odette Vanterpool", "person", ["Odette"])]);

        var found = await extractor.ExtractAsync("Odette said atlas is late, but Atlasses is not a word of the table.", ct);

        Assert.Equal(["atlas", "odette vanterpool"], found.Select(entity => entity.NormalizedName).Order());
        Assert.Empty(await extractor.ExtractAsync("Nothing to find here.", ct));
    }

    [Fact(Timeout = 120000)]
    public async Task The_library_graph_store_matches_the_terms_of_a_query_and_ranks_by_the_number_of_matches_inside_one_collection()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryGraphDocumentStore();
        var collection = Guid.NewGuid();
        GraphEntity Entity(string name, string type) => new($"{type}:{name.ToLowerInvariant()}", name, type, name.ToLowerInvariant());
        await store.IndexDocumentAsync(
            new GraphDocument(Guid.NewGuid(), "t", "Both", "both.md", [new GraphChunk("both-0", 0, "x", null, null, [Entity("Atlas", "project"), Entity("Ledger", "system")])]) { CollectionId = collection }, ct);
        await store.IndexDocumentAsync(
            new GraphDocument(Guid.NewGuid(), "t", "One", "one.md", [new GraphChunk("one-0", 0, "y", null, null, [Entity("Atlas", "project")])]) { CollectionId = collection }, ct);
        await store.IndexDocumentAsync(
            new GraphDocument(Guid.NewGuid(), "t", "Elsewhere", "e.md", [new GraphChunk("else-0", 0, "z", null, null, [Entity("Atlas", "project")])]) { CollectionId = Guid.NewGuid() }, ct);
        IGraphRetrievalBackend backend = new GraphRetrievalBackend(store);

        var results = await backend.SearchAsync("t", "Atlas and Ledger", 10, collection, ct);

        Assert.Equal(["both-0", "one-0"], results.Select(result => result.Id));
        Assert.Empty(await backend.SearchAsync("other-tenant", "Atlas", 10, collection, ct));
        Assert.Empty(await backend.SearchAsync("t", "zeppelin", 10, collection, ct));
    }

    [Fact(Timeout = 120000)]
    public async Task Every_graph_vector_result_names_its_document()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);

        var result = await lab.RunAsync(RetrievalLab.Configurations[3], Queries(), ct);

        Assert.All(result.Runs.SelectMany(run => run.Ranked), key => Assert.DoesNotMatch("^#", key));
    }

    [Fact(Timeout = 120000)]
    public async Task The_ingest_writes_entities_to_the_graph_and_the_queries_only_name_real_documents()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);
        var graph = lab.Services.GetRequiredService<IGraphDocumentStore>();
        var titles = LabData.Titles.Select(title => $"{title}#0").ToHashSet(StringComparer.Ordinal);

        var chunks = await graph.SearchAsync("sample-tenant", "Project Atlas is led by", 5, lab.Collection.Id, ct);
        var entities = await graph.GetChunkEntitiesAsync("sample-tenant", chunks[0].Id, ct);

        Assert.Equal(40, lab.Ingested.Count(file => file.Succeeded && file.ChunkCount == 1));
        Assert.Contains(entities, entity => entity.Name == "Odette Vanterpool");
        Assert.Contains(entities, entity => entity.Name == "Atlas");
        Assert.Equal(20, Queries().Count);
        Assert.All(Queries().SelectMany(query => query.Relevant.Keys), key => Assert.Contains(key, titles));
    }

    [Fact(Timeout = 120000)]
    public async Task A_custom_queries_file_and_folder_are_evaluated_with_the_same_harness()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(Path.GetTempPath(), "lari-samples-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "kb"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "kb", "Alpha.md"), "# Alpha\n\nAlpha covers refunds and invoices.\n", ct);
            await File.WriteAllTextAsync(Path.Combine(folder, "kb", "Beta.md"), "# Beta\n\nBeta covers shipping and tracking.\n", ct);
            var queries = Path.Combine(folder, "queries.json");
            await File.WriteAllTextAsync(queries, "[{\"id\":\"c1\",\"query\":\"refunds and invoices\",\"relevant\":{\"Alpha#0\":2}}]", ct);

            var run = await RunAppAsync(["--documents", Path.Combine(folder, "kb"), "--queries", queries], ct);

            Assert.Equal(0, run.Exit);
            Assert.Contains("Indexed 2 documents, 2 chunks; 1 queries with graded relevance.", run.Output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_the_key_and_the_neo4j_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var noCost = await RunAppAsync([], ct, name => name == "LARI_SAMPLE_MODE" ? "real" : null);
        var noKey = await RunAppAsync([], ct, name => name switch { "LARI_SAMPLE_MODE" => "real", "LARI_SAMPLE_CONFIRM_COST" => "1", _ => null });
        var noNeo4jUser = await RunAppAsync([], ct, name => name switch
        {
            "LARI_SAMPLE_MODE" => "real",
            "LARI_SAMPLE_CONFIRM_COST" => "1",
            "OPENROUTER_API_KEY" => "not-a-real-key",
            "LARI_SAMPLE_NEO4J_URI" => "bolt://neo4j.invalid:7687",
            _ => null
        });

        Assert.Equal(3, noCost.Exit);
        Assert.Equal(1, noKey.Exit);
        Assert.Contains("OPENROUTER_API_KEY", noKey.Output);
        Assert.Equal(1, noNeo4jUser.Exit);
        Assert.Contains("LARI_SAMPLE_NEO4J_USER", noNeo4jUser.Output);
        Assert.All(new[] { noCost, noKey, noNeo4jUser }, run => Assert.DoesNotContain("== Step 1", run.Output));
    }

    [Fact(Timeout = 120000)]
    public async Task Hyde_is_refused_offline_and_without_a_chat_client()
    {
        var ct = TestContext.Current.CancellationToken;

        var offline = await RunAppAsync(["--hyde"], ct);

        Assert.Equal(2, offline.Exit);
        Assert.Contains("--hyde needs real mode", offline.Output);
        await Assert.ThrowsAsync<ArgumentException>(() => RetrievalLab.CreateAsync(Options() with { Hyde = true }, ct));
    }

    [Fact(Timeout = 120000)]
    public async Task Offline_mode_ignores_the_endpoint_variables_of_the_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct, name => name switch { "LARI_SAMPLE_QDRANT_URL" => "http://never-used.invalid:6334", "LARI_SAMPLE_NEO4J_URI" => "bolt://never-used.invalid:7687", _ => null });

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain("never-used", run.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task A_relevance_floor_only_removes_results_and_never_changes_their_order()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);
        var queries = Queries();

        var baseline = await lab.RunAsync(RetrievalLab.Configurations[0], queries, ct);
        var floored = await lab.RunAsync(RetrievalLab.PolicyConfigurations.Single(config => config.Search.MinScore == RetrievalLab.VectorFloor), queries, ct);

        Assert.True(floored.MeanResults < baseline.MeanResults);
        Assert.True(floored.Recall5 <= baseline.Recall5);
        for (var i = 0; i < queries.Count; i++)
        {
            Assert.Equal(baseline.Runs[i].Ranked.Take(floored.Runs[i].Ranked.Count), floored.Runs[i].Ranked);
            Assert.All(floored.Runs[i].Scores, score => Assert.True(score >= RetrievalLab.VectorFloor));
        }
    }

    [Fact(Timeout = 120000)]
    public async Task The_heuristic_reranker_orders_the_candidate_pool_and_the_run_is_repeatable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);
        var queries = Queries();
        var reranked = RetrievalLab.PolicyConfigurations.Single(config => config.Search.RerankerKind == RerankerKind.Heuristic);

        var rrf = await lab.RunAsync(RetrievalLab.Configurations[1], queries, ct);
        var first = await lab.RunAsync(reranked, queries, ct);
        var second = await lab.RunAsync(reranked, queries, ct);

        Assert.Equal(first.Runs.Select(run => run.Ranked), second.Runs.Select(run => run.Ranked));
        for (var i = 0; i < queries.Count; i++)
        {
            // The reranker orders the whole candidate pool (deeper than the 10 results kept), so its top 10 can hold a chunk the fusion
            // alone ranked lower; the number of results does not change.
            Assert.Equal(rrf.Runs[i].Ranked.Count, first.Runs[i].Ranked.Count);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task A_result_carries_its_title_section_and_character_range_for_a_citation_and_no_page_for_markdown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var lab = await RetrievalLab.CreateAsync(Options(), ct);

        var results = await lab.SearchAsync(RetrievalLab.Configurations[1], Queries()[0].Query, ct);
        var citation = RetrievalLab.CitationOf(results[0]);

        Assert.Equal("Atlas overview", citation.Title);
        Assert.Equal("Atlas overview", citation.SectionPath);
        Assert.Equal(string.Empty, citation.Pages);
        Assert.Matches(@"^0-\d+$", citation.Characters);
    }

    [Fact(Timeout = 120000)]
    public async Task The_policy_step_is_printed_and_the_floor_is_not_applied_to_the_five_configurations()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct);

        Assert.Equal(0, run.Exit);
        Assert.Contains("== Step 5: Policy options: reranker and relevance floor", run.Output);
        Assert.Contains("RRF + heuristic reranker", run.Output);
        Assert.Contains("== Step 6: What a citation can carry", run.Output);
        Assert.All(RetrievalLab.Configurations, config => Assert.Null(config.Search.MinScore));
    }
}
