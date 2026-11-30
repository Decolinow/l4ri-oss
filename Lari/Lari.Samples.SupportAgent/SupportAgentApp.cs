using System.Text.Json;
using System.Globalization;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.SupportAgent;

/// <summary>The command-line flow of the sample. <see cref="Program"/> only calls <see cref="RunAsync"/>.</summary>
public static class SupportAgentApp
{
    /// <summary>The question that shows the retrieval configurations apart (used by <c>--policy</c>).</summary>
    public const string PolicyQuery = "biggest attachment on the Plus plan";

    /// <summary>The scripted conversation: user, session, message.</summary>
    public static IReadOnlyList<(string User, string Session, string Text)> Scenario { get; } =
    [
        (SupportDesk.Ana, "s1", "How do I keep my notes in sync when I work offline?"),
        (SupportDesk.Ana, "s1", "I use the Portuguese interface, please reply in Portuguese from now on."),
        (SupportDesk.Ana, "s2", "How can I export my notes to Markdown?"),
        (SupportDesk.Bruno, "s3", "How can I export my notes to Markdown?"),
        (SupportDesk.Bruno, "s3", "Does Acme Notes have an integration with Zeppelin Drive?"),
        (SupportDesk.Bruno, "s3", "How do I turn on dark mode?")
    ];

    /// <summary>
    /// Runs the sample. Options: <c>--json</c> (results as one JSON object), <c>--policy</c> (also compare retrieval
    /// configurations), <c>--interactive</c> (read questions from <paramref name="input"/>; <c>--user ana|bruno</c>).
    /// </summary>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="output">Where text goes.</param>
    /// <param name="input">Where interactive questions are read from (the console by default).</param>
    /// <param name="environment">Environment lookup (the process environment by default).</param>
    /// <param name="dataDirectory">The folder that holds <c>kb/</c> (<c>data</c> next to the program by default).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextReader? input = null,
        Func<string, string?>? environment = null,
        string? dataDirectory = null,
        CancellationToken cancellationToken = default)
    {
        environment ??= Environment.GetEnvironmentVariable;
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

        console.Banner("Support agent with retrieval and memory", mode);
        IChatClient? chat = null;
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null;
        var dimensions = BagOfWordsEmbeddingGenerator.Dimensions;
        var modelId = "scripted-model";
        if (mode.IsReal)
        {
            output.WriteLine("Real mode sends the help center articles (as embeddings requests) and every user message to OpenRouter.");
            if (!mode.TryConfirmCost(output))
            {
                return 3;
            }

            var key = environment("OPENROUTER_API_KEY");
            if (string.IsNullOrWhiteSpace(key))
            {
                output.WriteLine("Real mode needs OPENROUTER_API_KEY in the environment (enter it with the secure prompt, never on a command line).");
                return 1;
            }

            var options = new OpenRouterOptions { ApiKey = key };
            if (environment("OPENROUTER_MODEL") is { Length: > 0 } model)
            {
                options.Model = model;
            }

            if (environment("OPENROUTER_EMBED_MODEL") is { Length: > 0 } embedModel)
            {
                options.EmbedModel = embedModel;
            }

            modelId = options.Model;
            chat = new OpenRouterChatClient(options);
            embeddings = new OpenRouterEmbeddingGenerator(options);
            dimensions = int.TryParse(environment("LARI_SAMPLE_EMBED_DIMENSIONS"), out var parsed) ? parsed : 1536;
        }

        var data = dataDirectory ?? Path.Combine(AppContext.BaseDirectory, "data");
        var kbIndex = Array.IndexOf(args, "--kb");
        var knowledgeBase = kbIndex >= 0 && kbIndex + 1 < args.Length ? args[kbIndex + 1] : Path.Combine(data, "kb");
        await using var desk = await SupportDesk.CreateAsync(
            new SupportDeskOptions
            {
                KnowledgeBaseDirectory = knowledgeBase,
                ChatClient = chat,
                EmbeddingGenerator = embeddings,
                EmbeddingDimensions = dimensions,
                ModelId = modelId
            },
            cancellationToken);

        console.Step("Ingest the knowledge base");
        console.Table(
            "articles",
            ["Article", "Chunks"],
            desk.Ingested.Select(file => (IReadOnlyList<string>)
                [Path.GetFileNameWithoutExtension(file.FileName), file.Succeeded ? file.ChunkCount.ToString() : $"failed ({file.ErrorCode})"]).ToList());
        var totalChunks = desk.Ingested.Sum(file => file.ChunkCount);
        console.Line($"Indexed {desk.Ingested.Count(file => file.Succeeded)} articles, {totalChunks} chunks.");
        console.Result("chunks", totalChunks);

        if (args.Contains("--interactive", StringComparer.Ordinal))
        {
            await InteractiveAsync(console, desk, args, input ?? Console.In, cancellationToken);
        }
        else
        {
            var turns = new List<object>();
            (string User, string Session)? current = null;
            foreach (var (user, session, text) in Scenario)
            {
                var firstOfSession = current != (user, session);
                if (firstOfSession)
                {
                    console.Step($"Session {session}, user {user}");
                    current = (user, session);
                }

                var turn = await desk.AskAsync(user, session, text, cancellationToken);
                Print(console, desk, turn, firstOfSession);
                turns.Add(new { user, session, question = text, answer = turn.Answer, tools = turn.ToolCalls.Select(call => call.Name).ToArray() });
            }

            console.Result("turns", turns);

            await PrintFloorAsync(console, desk, cancellationToken);
        }

        if (args.Contains("--policy", StringComparer.Ordinal))
        {
            await PrintPolicyAsync(console, desk, args, cancellationToken);
        }

        if (args.Contains("--memory-ranking", StringComparer.Ordinal))
        {
            await PrintMemoryRankingAsync(console, desk, cancellationToken);
        }

        console.Line();
        console.Line("Done.");
        console.WriteResults();
        return 0;
    }

    private static async Task InteractiveAsync(
        SampleConsole console, SupportDesk desk, string[] args, TextReader input, CancellationToken cancellationToken)
    {
        var userIndex = Array.IndexOf(args, "--user");
        var user = userIndex >= 0 && userIndex + 1 < args.Length ? args[userIndex + 1] : SupportDesk.Ana;
        console.Step($"Interactive session for {user} (type exit to stop)");
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            Print(console, desk, await desk.AskAsync(user, "interactive", line.Trim(), cancellationToken), first: false);
        }
    }

    private static void Print(SampleConsole console, SupportDesk desk, TurnResult turn, bool first)
    {
        if (!first)
        {
            console.Line();
        }

        console.Line($"You ({turn.UserId}): {turn.Question}");
        foreach (var call in turn.ToolCalls)
        {
            console.Line($"  tool {call.Name} -> {Summarize(call)}");
        }

        console.Line($"Agent: {turn.Answer}");
    }

    /// <summary>One line that says what a tool call returned, without the passage text or any id.</summary>
    public static string Summarize(ToolCallRecord call)
    {
        if (call.IsError)
        {
            return "error: " + call.Result;
        }

        switch (call.Name)
        {
            case "search_knowledge_base":
            {
                var passages = RagToolResults.ParsePassages(call.Result);
                return passages.Count == 0
                    ? "no passages"
                    : $"{passages.Count} passages ({string.Join(", ", passages.Select(passage => $"{passage.Title} #{passage.Chunk}"))})";
            }

            case "search_document":
            {
                var matches = RagToolResults.ParseDocumentMatches(call.Result);
                var title = TitleOf(call.Result);
                return $"{matches.Count} matches in \"{title}\" (chunks {string.Join(", ", matches.Select(match => match.ChunkIndex?.ToString() ?? "?"))})";
            }

            case "search_memory":
            {
                using var document = JsonDocument.Parse(call.Result);
                if (!document.RootElement.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True)
                {
                    return "no saved memory";
                }

                var memories = document.RootElement.GetProperty("memories").EnumerateArray().ToList();
                return $"{memories.Count} memory: \"{memories[0].GetProperty("Content").GetString()}\"";
            }

            case "save_memory":
                return "saved (preference)";
            default:
                return "ok";
        }
    }

    private static string TitleOf(string documentSearchResult)
    {
        try
        {
            using var document = JsonDocument.Parse(documentSearchResult);
            return document.RootElement.TryGetProperty("Title", out var title) ? title.GetString() ?? "?" : "?";
        }
        catch (JsonException)
        {
            return "?";
        }
    }

    /// <summary>The user and session of the relevance floor step; the questions are one the help center covers and one it does not.</summary>
    public static IReadOnlyList<string> FloorQuestions { get; } =
    [
        "How can I export my notes to Markdown?",
        "Does Acme Notes have an integration with Zeppelin Drive?"
    ];

    private static async Task PrintFloorAsync(SampleConsole console, SupportDesk desk, CancellationToken cancellationToken)
    {
        console.Step("Relevance floor");
        console.Line($"Search: vector only, minimum score {SupportDesk.FloorSearch.MinScore?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} (offline similarity scale).");
        var turns = new List<object>();
        var first = true;
        foreach (var question in FloorQuestions)
        {
            var turn = await desk.WithSearchAsync(
                SupportDesk.FloorSearch,
                () => desk.AskAsync(SupportDesk.Bruno, "s4", question, cancellationToken),
                cancellationToken);
            Print(console, desk, turn, first);
            first = false;
            turns.Add(new { question, answer = turn.Answer, tools = turn.ToolCalls.Select(call => call.Name).ToArray() });
        }

        console.Result("floorTurns", turns);
    }

    private static async Task PrintMemoryRankingAsync(SampleConsole console, SupportDesk desk, CancellationToken cancellationToken)
    {
        console.Step("Compare memory ranking strategies");
        const string User = SupportDesk.Bruno;
        const string Query = "dark mode";
        (string Content, int Importance)[] memories =
        [
            ("Dark mode, dark mode: always dark mode, dark mode at night.", 1),
            ("Prefers dark mode on the phone.", 5),
            ("Dark mode is easier on the eyes.", 3),
            ("Shares a notebook with the team.", 2)
        ];
        foreach (var (content, importance) in memories)
        {
            await desk.SaveMemoryAsync(User, content, importance, cancellationToken: cancellationToken);
        }

        console.Line($"{memories.Length} memories saved for {User}; query: {Query}");
        var rows = new List<IReadOnlyList<string>>();
        var variants = new List<(string Name, Func<MemoryRankingPolicy, MemoryRankingPolicy> Policy)>();
        foreach (var strategy in Enum.GetValues<MemoryRankingStrategyKind>())
        {
            variants.Add((strategy.ToString(), policy => policy with { Strategy = strategy, ImportanceWeight = 1.0, RecencyHalfLifeHours = 24 }));
        }

        // Tier weights apply to the tiered fusions: here the full-text tier against the vector tier, in the weighted fusion.
        variants.Add(("WeightedFusion, fulltext 0.9 / vector 0.1", policy => policy with { Strategy = MemoryRankingStrategyKind.WeightedFusion, TierWeights = new Dictionary<string, double> { ["fulltext"] = 0.9, ["vector"] = 0.1 } }));
        variants.Add(("WeightedFusion, fulltext 0.1 / vector 0.9", policy => policy with { Strategy = MemoryRankingStrategyKind.WeightedFusion, TierWeights = new Dictionary<string, double> { ["fulltext"] = 0.1, ["vector"] = 0.9 } }));
        foreach (var (name, policy) in variants)
        {
            var results = await desk.SearchMemoryAsync(User, Query, policy, cancellationToken);
            rows.Add([name, results.Count.ToString(CultureInfo.InvariantCulture), string.Join(" | ", results.Select(result => $"i{result.Importance} {result.Score.ToString("0.00", CultureInfo.InvariantCulture)}"))]);
        }

        console.Table("memoryRanking", ["Strategy", "Results", "Order (importance, score)"], rows);
        console.Line("Equal scores are ordered newest first. The offline vectors count shared words, so the two tiers mostly agree.");

        console.Step("Auto-inject memories under a token budget");
        foreach (var budget in new int?[] { null, 20, 1000 })
        {
            var block = await desk.AutoInjectedMemoryAsync(
                User,
                Query,
                policy => budget is null ? policy : policy with { AutoInjectIntoContext = true, AutoInjectTokenBudget = budget, FinalTopK = 4 },
                cancellationToken);
            var label = budget is null ? "off (the default)" : $"on, budget {budget} tokens";
            var count = block is null ? 0 : block.Split('\n').Count(line => line.StartsWith("- memoryId=", StringComparison.Ordinal));
            console.Line($"Auto-inject {label}: {(count == 0 ? "nothing is added to the request" : $"{count} memories are added to the request")}");
        }
    }

    private static async Task PrintPolicyAsync(SampleConsole console, SupportDesk desk, string[] args, CancellationToken cancellationToken)
    {
        console.Step("Compare retrieval configurations");
        var queryIndex = Array.IndexOf(args, "--query");
        var query = queryIndex >= 0 && queryIndex + 1 < args.Length ? args[queryIndex + 1] : PolicyQuery;
        console.Line($"Query: {query}");
        var configs = new (string Name, HybridSearchConfig Config)[]
        {
            ("vector only", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = false }),
            ("keyword only", new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true }),
            ("vector + keyword (RRF)", SupportDesk.DefaultSearch)
        };
        var rows = new List<IReadOnlyList<string>>();
        foreach (var (name, config) in configs)
        {
            var ranking = await desk.RankAsync(query, config, cancellationToken);
            rows.Add([name, string.Join(" | ", ranking.Take(3))]);
        }

        console.Table("policy", ["Configuration", "Top 3 (title #chunk)"], rows);
        console.Line("Offline vectors count shared words only; a real embedding model also matches meaning.");
    }
}
