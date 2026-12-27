using System.Globalization;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.RetrievalLab;

/// <summary>The command-line flow of the sample. <see cref="Program"/> only calls <see cref="RunAsync"/>.</summary>
public static class RetrievalLabApp
{
    /// <summary>
    /// Runs the lab. Options: <c>--documents &lt;folder&gt;</c>, <c>--queries &lt;file&gt;</c>, <c>--entities &lt;file&gt;</c>, <c>--json</c>, <c>--hyde</c> (real mode: every search with HyDE),
    /// <c>--no-embedding-task</c> (embed without the query or document task), <c>--timings</c> (search latency and graph fallbacks),
    /// <c>--write-sample-data &lt;folder&gt;</c>. Exit codes: 0 done, 1 missing real-mode setting, 2 bad arguments, 3 not confirmed.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        Func<string, string?>? environment = null,
        string? dataDirectory = null,
        CancellationToken cancellationToken = default)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var data = dataDirectory ?? Path.Combine(AppContext.BaseDirectory, "data");
        if (Option(args, "--write-sample-data") is { } target)
        {
            LabData.Write(target);
            output.WriteLine("Wrote the synthetic knowledge base and queries.");
            return 0;
        }

        var console = new SampleConsole(args, output);
        SampleMode mode;
        try
        {
            mode = SampleMode.FromEnvironment(environment);
        }
        catch (ArgumentException exception)
        {
            output.WriteLine(exception.Message);
            return 2;
        }

        console.Banner("Graph and vector retrieval comparison", mode);
        var options = new RetrievalLabOptions
        {
            KnowledgeBaseDirectory = Option(args, "--documents") ?? Path.Combine(data, "kb"),
            EntitiesPath = Option(args, "--entities") ?? Path.Combine(data, "entities.json")
        };
        if (mode.IsReal)
        {
            var (real, exit) = RealMode(mode, environment, output, options);
            if (real is null)
            {
                return exit;
            }

            options = real;
        }

        if (args.Contains("--hyde"))
        {
            if (options.ChatClient is null)
            {
                output.WriteLine("--hyde needs real mode: the hypothetical answers are written by a chat model.");
                return 2;
            }

            options = options with { Hyde = true };
        }

        if (args.Contains("--no-embedding-task"))
        {
            options = options with { OmitEmbeddingTask = true };
        }

        var queriesPath = Option(args, "--queries") ?? Path.Combine(data, "queries.json");
        if (!Directory.Exists(options.KnowledgeBaseDirectory) || !File.Exists(queriesPath))
        {
            output.WriteLine("The documents folder or the queries file does not exist.");
            return 2;
        }

        var queries = RetrievalLab.LoadQueries(queriesPath);
        await using var lab = await RetrievalLab.CreateAsync(options, cancellationToken);

        console.Step("Ingest the knowledge base");
        console.Line($"Indexed {lab.Ingested.Count(file => file.Succeeded)} documents, {lab.Ingested.Sum(file => file.ChunkCount)} chunks; {queries.Count} queries with graded relevance.");
        console.Result("documents", lab.Ingested.Count(file => file.Succeeded));

        console.Step("Run the five configurations");
        var results = new List<ConfigResult>();
        foreach (var config in RetrievalLab.Configurations)
        {
            results.Add(await lab.RunAsync(config, queries, cancellationToken));
        }

        console.Table(
            "metrics",
            ["Configuration", "Recall@5", "MRR", "nDCG@10"],
            results.Select(result => (IReadOnlyList<string>)
                [result.Config.Name, Format(result.Recall5), Format(result.Mrr), Format(result.Ndcg10)]).ToList());

        // Off by default: times differ between runs, and two offline runs otherwise print the same text.
        if (args.Contains("--timings"))
        {
            console.Table(
                "timings",
                ["Configuration", "p50 ms", "p95 ms", "Graph fallbacks"],
                results.Select(result => (IReadOnlyList<string>)
                [
                    result.Config.Name,
                    result.LatencyMilliseconds(50).ToString("0.0", CultureInfo.InvariantCulture),
                    result.LatencyMilliseconds(95).ToString("0.0", CultureInfo.InvariantCulture),
                    result.GraphFallbacks.ToString(CultureInfo.InvariantCulture)
                ]).ToList());
        }

        console.Step("Queries where the configurations disagree");
        var disagreements = queries
            .Select((query, index) => (query, tops: results.Select(result => Top(result.Runs[index])).ToList()))
            .Where(item => item.tops.Distinct(StringComparer.Ordinal).Count() > 1)
            .ToList();
        console.Line($"{disagreements.Count} of {queries.Count} queries have a different top result in at least one configuration (top result shown).");
        console.Table(
            "disagreements",
            ["Query", .. RetrievalLab.Configurations.Select(config => ShortName(config.Name))],
            disagreements.Take(10).Select(item => (IReadOnlyList<string>)[item.query.Id, .. item.tops]).ToList());

        console.Step("Graph slower than its budget");
        var slow = results[^1];
        var vector = results[0];
        var graphTimeouts = lab.Latency.Timeouts;
        var sameOrder = slow.Runs.Zip(vector.Runs, (left, right) => left.Ranked.SequenceEqual(right.Ranked)).All(equal => equal);
        console.Line($"The 50 ms graph budget cut the graph search short on {graphTimeouts} of {queries.Count} queries; each of them continued with vector results only.");
        console.Line($"Ranking of the slow-graph run equals the vector-only ranking: {(sameOrder ? "yes" : "no")}.");

        console.Step("Policy options: reranker and relevance floor");
        var policy = new List<ConfigResult> { results[0], results[1] };
        foreach (var config in RetrievalLab.PolicyConfigurations)
        {
            policy.Add(await lab.RunAsync(config, queries, cancellationToken));
        }

        console.Table(
            "policy",
            ["Configuration", "Recall@5", "MRR", "Results/query", "Empty queries"],
            policy.Select(result => (IReadOnlyList<string>)
                [result.Config.Name, Format(result.Recall5), Format(result.Mrr), result.MeanResults.ToString("0.0", CultureInfo.InvariantCulture), result.EmptyQueries.ToString(CultureInfo.InvariantCulture)]).ToList());
        console.Line("A floor only removes results (it never adds any), so recall can fall and a query can come back empty; the scale of the floor depends on the ranking (see the guide).");

        console.Step("What a citation can carry");
        var cited = await lab.SearchAsync(RetrievalLab.Configurations[1], queries[0].Query, cancellationToken);
        if (cited.Count > 0)
        {
            var citation = RetrievalLab.CitationOf(cited[0]);
            console.Line($"Top result of {queries[0].Id}: title '{citation.Title}', section '{citation.SectionPath}', pages '{(citation.Pages.Length == 0 ? "none (Markdown has no pages)" : citation.Pages)}', characters '{(citation.Characters.Length == 0 ? "not recorded" : citation.Characters)}'.");
        }

        console.Line();
        console.Line(mode.IsReal
            ? "Real mode: these numbers come from your backends, your model and your queries file."
            : "These numbers come from hashed word counts, an idf keyword index and a lookup table of entities: they prove the harness, not the strategies.");
        console.Line("Done.");
        console.WriteResults();
        return 0;
    }

    private static string Top(QueryRun run) => run.Ranked.Count == 0 ? "-" : run.Ranked[0].Replace("#0", string.Empty, StringComparison.Ordinal);

    private static string ShortName(string name) => name switch
    {
        "vector only" => "vector",
        "keyword + vector (RRF)" => "RRF",
        "keyword + vector (weighted)" => "weighted",
        "graph + vector (GraphVector)" => "GraphVector",
        _ => "slow graph"
    };

    private static string Format(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static (RetrievalLabOptions? Options, int ExitCode) RealMode(
        SampleMode mode, Func<string, string?> environment, TextWriter output, RetrievalLabOptions options)
    {
        output.WriteLine("Real mode sends the documents and the entity extraction prompts to OpenRouter, and talks to the Qdrant and Neo4j you name.");
        if (!mode.TryConfirmCost(output))
        {
            return (null, 3);
        }

        var key = environment("OPENROUTER_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            output.WriteLine("Real mode needs OPENROUTER_API_KEY in the environment (enter it with the secure prompt, never on a command line).");
            return (null, 1);
        }

        var openRouter = new OpenRouterOptions { ApiKey = key };
        if (environment("OPENROUTER_MODEL") is { Length: > 0 } model)
        {
            openRouter.Model = model;
        }

        if (environment("OPENROUTER_EMBED_MODEL") is { Length: > 0 } embedModel)
        {
            openRouter.EmbedModel = embedModel;
        }

        string? qdrantHost = null;
        var qdrantPort = 6334;
        var qdrantHttps = false;
        if (environment("LARI_SAMPLE_QDRANT_URL") is { Length: > 0 } qdrant)
        {
            if (Uri.TryCreate(qdrant, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                qdrantHost = uri.Host;
                qdrantPort = uri.IsDefaultPort ? 6334 : uri.Port;
                qdrantHttps = uri.Scheme == "https";
            }
            else
            {
                var parts = qdrant.Split(':');
                qdrantHost = parts[0];
                qdrantPort = parts.Length > 1 && int.TryParse(parts[1], out var port) ? port : 6334;
            }
        }

        var neo4jUri = environment("LARI_SAMPLE_NEO4J_URI");
        var neo4jUser = environment("LARI_SAMPLE_NEO4J_USER");
        var neo4jPassword = environment("LARI_SAMPLE_NEO4J_PASSWORD");
        if (!string.IsNullOrWhiteSpace(neo4jUri) && (string.IsNullOrWhiteSpace(neo4jUser) || string.IsNullOrWhiteSpace(neo4jPassword)))
        {
            output.WriteLine("LARI_SAMPLE_NEO4J_URI needs LARI_SAMPLE_NEO4J_USER and LARI_SAMPLE_NEO4J_PASSWORD (a secure prompt, never a file or a command line).");
            return (null, 1);
        }

        return (options with
        {
            ChatClient = new OpenRouterChatClient(openRouter),
            EmbeddingGenerator = new OpenRouterEmbeddingGenerator(openRouter),
            EmbeddingDimensions = int.TryParse(environment("LARI_SAMPLE_EMBED_DIMENSIONS"), out var dimensions) ? dimensions : 1536,
            Backends = new RealBackends(
                qdrantHost,
                qdrantPort,
                qdrantHttps,
                string.IsNullOrWhiteSpace(neo4jUri) ? null : neo4jUri,
                neo4jUser ?? string.Empty,
                neo4jPassword ?? string.Empty)
        }, 0);
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
