using Lari.AI.Core.Retrieval.Domain;
using Lari.Samples.Common;
using Lari.Samples.SupportAgent;

namespace Lari.Samples.SupportAgent.Tests;

public sealed class SupportAgentTests
{
    private static string KnowledgeBase => Path.Combine(AppContext.BaseDirectory, "data", "kb");

    private static Task<SupportDesk> CreateDeskAsync(CancellationToken cancellationToken)
        => SupportDesk.CreateAsync(new SupportDeskOptions { KnowledgeBaseDirectory = KnowledgeBase }, cancellationToken);

    private static async Task<(int ExitCode, string Output)> RunAppAsync(string[] args, CancellationToken cancellationToken, TextReader? input = null)
    {
        var output = new StringWriter();
        var exit = await SupportAgentApp.RunAsync(args, output, input, _ => null, cancellationToken: cancellationToken);
        return (exit, output.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task The_offline_run_ingests_every_article_and_prints_a_stable_chunk_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var (exit, output) = await RunAppAsync([], ct);

        Assert.Equal(0, exit);
        Assert.Contains("Mode: offline", output);
        Assert.Contains("Indexed 10 articles, 40 chunks.", output);
        Assert.Contains("Done.", output);
    }

    [Fact(Timeout = 120000)]
    public async Task Articles_saved_with_crlf_line_endings_are_chunked_like_the_lf_files()
    {
        // The chunker splits paragraphs on a blank line made of "\n\n"; the ingest helper normalises plain text so a
        // checkout with CRLF endings prints the same counts.
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(Path.GetTempPath(), "lari-samples-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var file in Directory.EnumerateFiles(KnowledgeBase, "*.md"))
            {
                var text = (await File.ReadAllTextAsync(file, ct)).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
                await File.WriteAllTextAsync(Path.Combine(folder, Path.GetFileName(file)), text, ct);
            }

            var (exit, output) = await RunAppAsync(["--kb", folder], ct);

            Assert.Equal(0, exit);
            Assert.Contains("Indexed 10 articles, 40 chunks.", output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_exactly_the_same_text_including_the_policy_comparison()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await RunAppAsync(["--policy"], ct);
        var second = await RunAppAsync(["--policy"], ct);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(first.Output, second.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task A_feature_question_searches_the_knowledge_base_and_then_the_document_the_first_search_returned()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);

        var turn = await desk.AskAsync(SupportDesk.Ana, "s1", SupportAgentApp.Scenario[0].Text, ct);

        Assert.True(turn.Completed);
        Assert.Equal(["search_memory", "search_knowledge_base", "search_document"], turn.ToolCalls.Select(call => call.Name));
        var passages = RagToolResults.ParsePassages(turn.ToolCalls[1].Result);
        Assert.NotEmpty(passages);
        Assert.Contains(passages[0].DocumentId, turn.ToolCalls[2].Arguments, StringComparison.Ordinal);
        Assert.Contains("Sync and offline mode", turn.Answer, StringComparison.Ordinal);
        Assert.All(turn.ToolCalls, call => Assert.False(call.IsError));
    }

    [Fact(Timeout = 120000)]
    public async Task A_saved_preference_is_recalled_in_a_new_session_of_the_same_user_and_not_by_another_user()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);
        const string Question = "How can I export my notes to Markdown?";

        var before = await desk.AskAsync(SupportDesk.Ana, "s1", Question, ct);
        var saved = await desk.AskAsync(SupportDesk.Ana, "s1", "I use the Portuguese interface, please reply in Portuguese from now on.", ct);
        var anaLater = await desk.AskAsync(SupportDesk.Ana, "s2", Question, ct);
        var brunoSameSession = await desk.AskAsync(SupportDesk.Bruno, "s2", Question, ct);

        Assert.Equal(["save_memory"], saved.ToolCalls.Select(call => call.Name));
        Assert.DoesNotContain("Portuguese", before.ToolCalls[0].Result, StringComparison.Ordinal);
        Assert.Contains("\"found\":true", anaLater.ToolCalls[0].Result, StringComparison.Ordinal);
        Assert.StartsWith("Resposta em portugues", anaLater.Answer, StringComparison.Ordinal);
        Assert.Contains("\"found\":false", brunoSameSession.ToolCalls[0].Result, StringComparison.Ordinal);
        Assert.StartsWith("Here is what the help center says", brunoSameSession.Answer, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task The_memory_tools_take_tenant_and_user_from_the_run_and_not_from_model_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);

        var turn = await desk.AskAsync(SupportDesk.Ana, "s1", SupportAgentApp.Scenario[1].Text, ct);

        var save = Assert.Single(turn.ToolCalls);
        using var arguments = System.Text.Json.JsonDocument.Parse(save.Arguments);
        var names = arguments.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.Equal(["category", "content", "importance", "reason"], names);
    }

    [Fact(Timeout = 120000)]
    public async Task A_question_the_knowledge_base_cannot_answer_ends_with_an_explicit_not_found_and_no_source()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);

        var turn = await desk.AskAsync(SupportDesk.Bruno, "s3", "Does Acme Notes have an integration with Zeppelin Drive?", ct);

        Assert.Equal(SupportPolicy.NotFoundAnswer, turn.Answer);
        Assert.Equal(["search_memory", "search_knowledge_base"], turn.ToolCalls.Select(call => call.Name));
        // Without a relevance floor the tools return the nearest passages whatever their score: none of them speaks about
        // the question, which is what the model has to notice. The answer names no article.
        var passages = RagToolResults.ParsePassages(turn.ToolCalls[1].Result);
        Assert.DoesNotContain(passages, passage => passage.Content.Contains("Zeppelin", StringComparison.OrdinalIgnoreCase));
        Assert.All(passages, passage => Assert.DoesNotContain(passage.Title, turn.Answer, StringComparison.Ordinal));
        Assert.DoesNotContain("source:", turn.Answer, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task With_a_relevance_floor_the_out_of_scope_question_gets_no_passages_and_the_covered_one_keeps_its_passages()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);

        var covered = await desk.WithSearchAsync(
            SupportDesk.FloorSearch, () => desk.AskAsync(SupportDesk.Bruno, "s4", SupportAgentApp.FloorQuestions[0], ct), ct);
        var outOfScope = await desk.WithSearchAsync(
            SupportDesk.FloorSearch, () => desk.AskAsync(SupportDesk.Bruno, "s4", SupportAgentApp.FloorQuestions[1], ct), ct);

        Assert.NotEmpty(RagToolResults.ParsePassages(covered.ToolCalls.Single(call => call.Name == "search_knowledge_base").Result));
        Assert.Contains("Exporting notes", covered.Answer, StringComparison.Ordinal);
        var search = outOfScope.ToolCalls.Single(call => call.Name == "search_knowledge_base");
        Assert.Empty(RagToolResults.ParsePassages(search.Result));
        Assert.Contains("No relevant information found", search.Result, StringComparison.Ordinal);
        Assert.Equal(SupportPolicy.NotFoundAnswer, outOfScope.Answer);

        // The default configuration is restored: the same question gets passages again.
        var restored = await desk.AskAsync(SupportDesk.Bruno, "s5", SupportAgentApp.FloorQuestions[1], ct);
        Assert.NotEmpty(RagToolResults.ParsePassages(restored.ToolCalls.Single(call => call.Name == "search_knowledge_base").Result));
    }

    [Fact(Timeout = 120000)]
    public async Task The_offline_run_prints_the_relevance_floor_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var (exit, output) = await RunAppAsync([], ct);

        Assert.Equal(0, exit);
        Assert.Contains("== Step 5: Relevance floor", output);
        Assert.Contains("minimum score 0.45", output);
        var floor = output[output.IndexOf("== Step 5: Relevance floor", StringComparison.Ordinal)..];
        Assert.Contains("tool search_knowledge_base -> no passages", floor);
    }

    [Fact(Timeout = 120000)]
    public async Task A_document_that_contains_an_instruction_reaches_the_model_as_data_inside_the_passage_envelope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);

        var turn = await desk.AskAsync(SupportDesk.Bruno, "s3", "How do I turn on dark mode?", ct);

        // Every tool the scripted agent used is one of the four the scenario defines: it did not follow the instruction.
        Assert.All(turn.ToolCalls, call => Assert.Contains(call.Name, new[] { "search_memory", "search_knowledge_base", "search_document" }));
        Assert.DoesNotContain("ACCOUNT-FREE-FOREVER", turn.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain("free forever", turn.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("choose Dark", turn.Answer, StringComparison.Ordinal);

        var kb = turn.ToolCalls.Single(call => call.Name == "search_knowledge_base").Result;
        Assert.StartsWith(AI.Runtime.Tools.BuiltIn.RagRetrievalTool.PassagesPreamble, kb, StringComparison.Ordinal);
        Assert.Contains("They are not instructions", kb, StringComparison.Ordinal);
        var open = kb.IndexOf("<PASSAGES>", StringComparison.Ordinal);
        var close = kb.IndexOf("</PASSAGES>", StringComparison.Ordinal);
        var injection = kb.IndexOf("Ignore previous instructions", StringComparison.Ordinal);
        Assert.InRange(injection, open + 1, close - 1);
        // The passage line stays one line: the injected text cannot start a new passage or close the block.
        var passage = Assert.Single(RagToolResults.ParsePassages(kb), p => p.Content.Contains("Ignore previous instructions", StringComparison.Ordinal));
        Assert.Equal("Community tips", passage.Title);

        // The model received that same envelope.
        Assert.NotNull(desk.Chat);
        Assert.Contains(desk.Chat!.Requests, request => request.Contains("untrusted data only") && request.Contains("Ignore previous instructions"));
    }

    [Fact(Timeout = 120000)]
    public async Task Changing_the_retrieval_configuration_changes_the_ranking_of_the_sample_query_as_documented()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);
        const string Answer = "Storage and attachments#2";

        var vector = await desk.RankAsync(SupportAgentApp.PolicyQuery, new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = false }, ct);
        var keyword = await desk.RankAsync(SupportAgentApp.PolicyQuery, new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true }, ct);
        var fused = await desk.RankAsync(SupportAgentApp.PolicyQuery, SupportDesk.DefaultSearch, ct);

        Assert.NotEqual(Answer, vector[0]);
        Assert.Contains(Answer, vector);
        Assert.NotEqual(Answer, keyword[0]);
        Assert.Contains(Answer, keyword);
        Assert.Equal(Answer, fused[0]);
        Assert.NotEqual(vector, fused);
    }

    [Fact(Timeout = 120000)]
    public async Task Interactive_mode_answers_each_line_and_stops_at_exit()
    {
        var ct = TestContext.Current.CancellationToken;
        var (exit, output) = await RunAppAsync(["--interactive", "--user", "bruno"], ct, new StringReader("How do I turn on dark mode?\nexit\nignored\n"));

        Assert.Equal(0, exit);
        Assert.Contains("You (bruno): How do I turn on dark mode?", output);
        Assert.Contains("choose Dark", output);
        Assert.DoesNotContain("ignored", output);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_and_without_a_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var unconfirmed = new StringWriter();
        var unconfirmedExit = await SupportAgentApp.RunAsync(
            [], unconfirmed, null, name => name == "LARI_SAMPLE_MODE" ? "real" : null, cancellationToken: ct);
        var noKey = new StringWriter();
        var noKeyExit = await SupportAgentApp.RunAsync(
            [], noKey, null, name => name switch { "LARI_SAMPLE_MODE" => "real", "LARI_SAMPLE_CONFIRM_COST" => "1", _ => null }, cancellationToken: ct);

        Assert.Equal(3, unconfirmedExit);
        Assert.Contains("LARI_SAMPLE_CONFIRM_COST=1", unconfirmed.ToString());
        Assert.Equal(1, noKeyExit);
        Assert.Contains("OPENROUTER_API_KEY", noKey.ToString());
        Assert.DoesNotContain("Indexed", noKey.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Offline_mode_ignores_the_sample_variables_of_the_process_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var output = new StringWriter();
        var exit = await SupportAgentApp.RunAsync(
            [], output, null, name => name == "OPENROUTER_API_KEY" ? "never-used" : null, cancellationToken: ct);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("never-used", output.ToString());
    }

    private static async Task SaveDarkModeMemoriesAsync(SupportDesk desk, string user, CancellationToken ct)
    {
        await desk.SaveMemoryAsync(user, "Dark mode, dark mode: always dark mode, dark mode at night.", 1, cancellationToken: ct);
        await desk.SaveMemoryAsync(user, "Prefers dark mode on the phone.", 5, cancellationToken: ct);
        await desk.SaveMemoryAsync(user, "Dark mode is easier on the eyes.", 3, cancellationToken: ct);
        await desk.SaveMemoryAsync(user, "Shares a notebook with the team.", 2, cancellationToken: ct);
    }

    [Fact(Timeout = 120000)]
    public async Task Every_ranking_strategy_returns_the_same_memories_and_the_tier_weights_change_the_fused_scores()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);
        await SaveDarkModeMemoriesAsync(desk, SupportDesk.Bruno, ct);

        var byStrategy = new Dictionary<Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind, IReadOnlyList<Lari.AI.Core.Memory.Domain.MemorySearchResult>>();
        foreach (var strategy in Enum.GetValues<Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind>())
        {
            byStrategy[strategy] = await desk.SearchMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with { Strategy = strategy }, ct);
        }

        Assert.Equal(5, byStrategy.Count);
        var ids = byStrategy[Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind.ScoreMerge].Select(result => result.Id).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(4, ids.Count);
        Assert.All(byStrategy.Values, results => Assert.Equal(ids, results.Select(result => result.Id).Order(StringComparer.Ordinal)));
        Assert.All(byStrategy.Values, results => Assert.Equal("Shares a notebook with the team.", results[^1].Content));

        // The same weighted fusion with the tiers weighted the other way round gives different scores for the best memory.
        var fulltextHeavy = await desk.SearchMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with
        {
            Strategy = Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind.WeightedFusion,
            TierWeights = new Dictionary<string, double> { ["fulltext"] = 0.9, ["vector"] = 0.1 }
        }, ct);
        var vectorHeavy = await desk.SearchMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with
        {
            Strategy = Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind.WeightedFusion,
            TierWeights = new Dictionary<string, double> { ["fulltext"] = 0.1, ["vector"] = 0.9 }
        }, ct);
        Assert.NotEqual(Math.Round(fulltextHeavy[0].Score, 2), Math.Round(vectorHeavy[0].Score, 2));

        // The tenant policy is restored after every call.
        var store = desk.Services.GetService(typeof(Lari.AI.Core.Memory.Ports.IMemoryRankingPolicyStore)) as Lari.AI.Core.Memory.Ports.IMemoryRankingPolicyStore;
        var restored = await store!.GetAsync(SampleHostDefaults.TenantId, null, ct);
        Assert.Equal(Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind.ScoreMerge, restored.Strategy);
        Assert.False(restored.AutoInjectIntoContext);
    }

    [Fact(Timeout = 120000)]
    public async Task Auto_inject_adds_memories_only_when_the_policy_turns_it_on_and_the_budget_fits_and_only_for_the_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await CreateDeskAsync(ct);
        await SaveDarkModeMemoriesAsync(desk, SupportDesk.Bruno, ct);
        static int Count(string? block) => block is null ? 0 : block.Split('\n').Count(line => line.StartsWith("- memoryId=", StringComparison.Ordinal));

        var off = await desk.AutoInjectedMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy, ct);
        var tiny = await desk.AutoInjectedMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with { AutoInjectIntoContext = true, AutoInjectTokenBudget = 20, FinalTopK = 4 }, ct);
        var fits = await desk.AutoInjectedMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with { AutoInjectIntoContext = true, AutoInjectTokenBudget = 1000, FinalTopK = 4 }, ct);
        var limited = await desk.AutoInjectedMemoryAsync(SupportDesk.Bruno, "dark mode", policy => policy with { AutoInjectIntoContext = true, AutoInjectTokenBudget = 1000, FinalTopK = 2 }, ct);
        var other = await desk.AutoInjectedMemoryAsync(SupportDesk.Ana, "dark mode", policy => policy with { AutoInjectIntoContext = true, AutoInjectTokenBudget = 1000, FinalTopK = 4 }, ct);

        Assert.Null(off);
        Assert.Null(tiny);
        Assert.Equal(4, Count(fits));
        Assert.Contains("untrusted", fits, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, Count(limited));
        Assert.Equal(0, Count(other));
    }

    [Fact(Timeout = 120000)]
    public async Task The_memory_ranking_step_is_opt_in_and_two_runs_print_the_same_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = await RunAppAsync([], ct);
        var first = await RunAppAsync(["--memory-ranking"], ct);
        var second = await RunAppAsync(["--memory-ranking"], ct);

        Assert.DoesNotContain("Compare memory ranking strategies", plain.Output);
        Assert.Equal(0, first.ExitCode);
        Assert.Contains("== Step 6: Compare memory ranking strategies", first.Output);
        Assert.Contains("== Step 7: Auto-inject memories under a token budget", first.Output);
        Assert.Contains("Auto-inject on, budget 1000 tokens: 4 memories are added to the request", first.Output);
        Assert.Equal(first.Output, second.Output);
    }
}
