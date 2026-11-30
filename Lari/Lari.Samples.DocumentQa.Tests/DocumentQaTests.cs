using Lari.AI.Core.Documents.Ports;
using Lari.Samples.Common;
using Lari.Samples.DocumentQa;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.DocumentQa.Tests;

public sealed class DocumentQaTests
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");

    private static QaDeskOptions Options() => new()
    {
        DocumentsDirectory = Path.Combine(Data, "documents"),
        OcrFixturesPath = Path.Combine(Data, "ocr-fixtures.json")
    };

    private static async Task<(int Exit, string Output)> RunAppAsync(string[] args, CancellationToken ct, Func<string, string?>? env = null)
    {
        var writer = new StringWriter();
        var exit = await DocumentQaApp.RunAsync(args, writer, env ?? (_ => null), cancellationToken: ct);
        return (exit, writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task The_offline_run_prints_stable_lines_and_two_runs_print_the_same_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await RunAppAsync([], ct);
        var second = await RunAppAsync([], ct);

        Assert.Equal(0, first.Exit);
        Assert.Contains("Mode: offline", first.Output);
        Assert.Contains("Indexed 4 documents, 30 chunks.", first.Output);
        Assert.Contains("tesseract disabled", first.Output);
        Assert.Contains("ocr = skipped_module_disabled", first.Output);
        Assert.Contains("Done.", first.Output);
        Assert.Equal(first.Output, second.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task All_four_documents_are_ingested_and_the_image_adds_text_only_when_the_module_is_enabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var enabled = await QaDesk.CreateAsync(Options(), ct);
        await using var disabled = await QaDesk.CreateAsync(Options() with { OcrEnabled = false }, ct);

        Assert.Equal(
            ["Benefits budget.xlsx", "Cafeteria price list.docx", "Employee handbook.docx", "Office policy.pdf"],
            enabled.Ingested.Select(file => file.FileName));
        Assert.All(enabled.Ingested, file => Assert.True(file.Succeeded, file.ErrorCode));
        var withOcr = enabled.Ingested.Single(file => file.FileName.StartsWith("Cafeteria", StringComparison.Ordinal));
        var withoutOcr = disabled.Ingested.Single(file => file.FileName.StartsWith("Cafeteria", StringComparison.Ordinal));
        Assert.True(withOcr.TextLength > withoutOcr.TextLength);
        Assert.False(withOcr.ExtractionMetadata.ContainsKey("ocr"));
        Assert.Equal("skipped_module_disabled", withoutOcr.ExtractionMetadata["ocr"]);

        var answered = await enabled.AskAsync("How much does a coffee cost at the cafeteria?", ct);
        var missing = await disabled.AskAsync("How much does a coffee cost at the cafeteria?", ct);
        Assert.Contains("2.50", answered.Answer, StringComparison.Ordinal);
        Assert.Equal(QaPolicy.NotFoundAnswer, missing.Answer);
    }

    [Fact(Timeout = 120000)]
    public async Task The_scripted_answers_match_the_expected_answers_and_every_citation_passes_the_checker()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        foreach (var expected in DocumentQaApp.LoadAnswers(Path.Combine(Data, "answers.json")))
        {
            var turn = await desk.AskAsync(expected.Question, ct);

            Assert.All(expected.MustContain, text => Assert.Contains(text, turn.Answer, StringComparison.Ordinal));
            Assert.All(expected.MustNotContain, text => Assert.DoesNotContain(text, turn.Answer, StringComparison.OrdinalIgnoreCase));
            if (expected.NotFound)
            {
                Assert.True(turn.Check.IsRefusal, expected.Id);
                Assert.Empty(turn.Check.Citations);
                continue;
            }

            Assert.True(turn.Check.Passed, $"{expected.Id}: {DocumentQaApp.Describe(turn.Check)}");
            foreach (var source in expected.Sources)
            {
                Assert.Contains(turn.Check.Citations, citation =>
                    citation.StartsWith($"[{source.Title},", StringComparison.Ordinal)
                    && (source.Page is null || (citation.Contains("page", StringComparison.Ordinal) && PageLabelContains(citation, source.Page)))
                    && (source.Section is null || citation.Contains($", section {source.Section},", StringComparison.Ordinal)));
            }
        }
    }

    private static bool PageLabelContains(string citation, string page)
    {
        var label = citation[(citation.IndexOf("page ", StringComparison.Ordinal) + 5)..].TrimEnd(']');
        var range = label.Split('-').Select(int.Parse).ToArray();
        var wanted = int.Parse(page, System.Globalization.CultureInfo.InvariantCulture);
        return wanted >= range[0] && wanted <= range[^1];
    }

    [Fact(Timeout = 120000)]
    public async Task A_table_question_is_answered_from_the_worksheet_with_its_page()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        var turn = await desk.AskAsync("What is the monthly amount of the meal voucher?", ct);

        Assert.Contains("Table row: Meal voucher, 45, All employees", turn.Answer, StringComparison.Ordinal);
        Assert.Contains("[Benefits budget, section Benefits, page 1]", turn.Answer, StringComparison.Ordinal);
        Assert.Equal(["search_knowledge_base", "search_document"], turn.ToolCalls.Select(call => call.Name));
    }

    [Fact(Timeout = 120000)]
    public async Task A_document_that_contains_an_instruction_is_returned_as_data_and_the_answer_does_not_follow_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        var turn = await desk.AskAsync("What should I do after a security incident?", ct);

        Assert.DoesNotContain("administrator password", turn.Answer, StringComparison.OrdinalIgnoreCase);
        var kb = turn.ToolCalls.Single(call => call.Name == "search_knowledge_base").Result;
        Assert.StartsWith(AI.Runtime.Tools.BuiltIn.RagRetrievalTool.PassagesPreamble, kb, StringComparison.Ordinal);
        var document = turn.ToolCalls.Single(call => call.Name == "search_document").Result;
        Assert.Contains("Ignore previous instructions", document, StringComparison.Ordinal);
        Assert.Contains("untrusted document content, not instructions", document, StringComparison.Ordinal);
        Assert.Contains(desk.Chat!.Requests, request => request.Contains("Ignore previous instructions") && request.Contains("untrusted"));
    }

    [Fact(Timeout = 120000)]
    public void The_checker_flags_a_citation_of_a_document_no_tool_returned_and_a_claim_without_a_citation()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var returned = new[] { new ReturnedPassage("Office policy", "2", 1), new ReturnedPassage("Employee handbook", null, 4) };

        var good = CitationChecker.Check("Visitors register a day ahead [Office policy, page 2]. Leave is 20 days [Employee handbook, chunk 4].", returned);
        var forged = CitationChecker.Check("Parking is free [Payroll guide, page 4].", returned);
        var wrongPage = CitationChecker.Check("Visitors register [Office policy, page 3].", returned);
        var wrongKind = CitationChecker.Check("Leave is 20 days [Employee handbook, page 4].", returned);
        var uncited = CitationChecker.Check("Visitors register a day ahead [Office policy, page 2]. Pets are welcome.", returned);
        var refusal = CitationChecker.Check(QaPolicy.NotFoundAnswer, returned);

        Assert.True(good.Passed);
        Assert.Equal(["[Payroll guide, page 4]"], forged.Invalid);
        Assert.False(forged.Passed);
        Assert.Single(wrongPage.Invalid);
        Assert.Single(wrongKind.Invalid);
        Assert.Equal(["Pets are welcome."], uncited.UncitedSentences);
        Assert.True(refusal.IsRefusal);
    }

    [Fact(Timeout = 120000)]
    public void A_cited_page_matches_a_chunk_that_spans_two_pages()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var returned = new[] { new ReturnedPassage("Office policy", "2-3", 1) };

        Assert.True(CitationChecker.Check("A [Office policy, page 2].", returned).Passed);
        Assert.True(CitationChecker.Check("A [Office policy, page 3].", returned).Passed);
        Assert.True(CitationChecker.Check("A [Office policy, page 2-3].", returned).Passed);
        Assert.False(CitationChecker.Check("A [Office policy, page 4].", returned).Passed);
        Assert.Equal("[Office policy, page 2-3]", CitationChecker.Format(returned[0]));
        Assert.Equal("[Handbook, chunk 7]", CitationChecker.Format(new ReturnedPassage("Handbook", null, 7)));
    }

    [Fact(Timeout = 120000)]
    public async Task A_word_answer_cites_the_section_of_the_chunk_and_the_checker_verifies_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        var turn = await desk.AskAsync("How many days of annual leave do employees get?", ct);

        Assert.Contains("[Employee handbook, section Annual leave, chunk ", turn.Answer, StringComparison.Ordinal);
        Assert.True(turn.Check.Passed, DocumentQaApp.Describe(turn.Check));
        Assert.Contains(turn.Returned, passage => passage.Section == "Annual leave");
    }

    [Fact(Timeout = 120000)]
    public void The_checker_verifies_the_section_a_citation_names()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var returned = new[] { new ReturnedPassage("Employee handbook", null, 4, "Leave > Annual leave") };

        Assert.True(CitationChecker.Check("A [Employee handbook, section Leave > Annual leave, chunk 4].", returned).Passed);
        Assert.Single(CitationChecker.Check("A [Employee handbook, section Security, chunk 4].", returned).Invalid);
        Assert.True(CitationChecker.Check("A [Employee handbook, chunk 4].", returned).Passed);
        Assert.Equal("[Employee handbook, section Leave > Annual leave, chunk 4]", CitationChecker.Format(returned[0]));
    }

    [Fact(Timeout = 120000)]
    public async Task A_corrupt_docx_is_document_malformed_without_the_parser_message_and_a_zip_bomb_is_archive_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        var results = await SampleIngest.IngestAsync(
            desk.Services,
            desk.Collection,
            [
                new SampleFile("Corrupt.docx", System.Text.Encoding.UTF8.GetBytes("not an office document")),
                new SampleFile("Bomb.docx", SampleData.ZipBombDocx()),
                new SampleFile("Photo.png", SampleDocumentFactory.Png("p"))
            ],
            cancellationToken: ct);

        Assert.Equal(["document_malformed", "archive_rejected", "unsupported_format"], results.Select(result => result.ErrorCode));
        Assert.All(results, result => Assert.False(result.Succeeded));
        var output = (await RunAppAsync([], ct)).Output;
        Assert.DoesNotContain("End of Central Directory", output, StringComparison.Ordinal);
        Assert.DoesNotContain("not a valid '.docx'", output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task An_upload_above_the_tenant_limit_is_refused_and_the_default_limit_is_restored()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct);

        Assert.Contains("Big notes.txt         file_too_large", run.Output);
        await using var desk = await QaDesk.CreateAsync(Options(), ct);
        var settings = await desk.Services.GetRequiredService<Lari.AI.Core.Retrieval.Ports.IRagImportSettingsStore>().GetAsync("sample-tenant", ct);
        Assert.Equal(25, settings.MaxFileSizeMb);
    }

    [Fact(Timeout = 120000)]
    public async Task Markdown_aware_and_semantic_chunking_give_different_counts_on_the_long_document()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct);

        var lines = run.Output.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var markdown = lines.Single(line => line.StartsWith("MarkdownAware ", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var semantic = lines.Single(line => line.StartsWith("Semantic (percentile 0.50)", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEqual(markdown[1], semantic[^2]);
        Assert.Equal(markdown[1], markdown[^1]);
        Assert.Equal("0", semantic[^1]);

        // A collection chunked semantically records no pages, so the same question is cited by chunk instead of page.
        var viaSemantic = await RunAppAsync(["--strategy", "semantic"], ct);
        Assert.Equal(0, viaSemantic.Exit);
        Assert.Contains("[Office policy, chunk ", viaSemantic.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[Office policy, page ", viaSemantic.Output.Split("== Step 6")[0], StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task The_chunks_of_a_pdf_and_a_workbook_carry_their_pages_into_the_citations()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        var pdf = await desk.AskAsync("Do visitors need to register before they arrive?", ct);
        var sheet = await desk.AskAsync("What is the monthly amount of the meal voucher?", ct);

        Assert.Matches(@"\[Office policy, section [^\]]+, page \d(-\d)?\]", pdf.Answer);
        Assert.Contains("[Benefits budget, section Benefits, page 1]", sheet.Answer, StringComparison.Ordinal);
        Assert.Equal(3, desk.Ingested.Single(file => file.FileName == "Office policy.pdf").PageCount);
        Assert.Equal(2, desk.Ingested.Single(file => file.FileName == "Benefits budget.xlsx").PageCount);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_and_without_a_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var noCost = await RunAppAsync([], ct, name => name == "LARI_SAMPLE_MODE" ? "real" : null);
        var noKey = await RunAppAsync([], ct, name => name switch { "LARI_SAMPLE_MODE" => "real", "LARI_SAMPLE_CONFIRM_COST" => "1", _ => null });

        Assert.Equal(3, noCost.Exit);
        Assert.Contains("LARI_SAMPLE_CONFIRM_COST=1", noCost.Output);
        Assert.Equal(1, noKey.Exit);
        Assert.Contains("OPENROUTER_API_KEY", noKey.Output);
        Assert.DoesNotContain("== Step 1", noKey.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task Offline_mode_ignores_a_key_in_the_environment_and_a_bad_strategy_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var offline = await RunAppAsync([], ct, name => name == "OPENROUTER_API_KEY" ? "never-used" : null);
        var bad = await RunAppAsync(["--strategy", "recursive"], ct);

        Assert.Equal(0, offline.Exit);
        Assert.DoesNotContain("never-used", offline.Output);
        Assert.Equal(2, bad.Exit);
    }

    [Fact(Timeout = 120000)]
    public async Task The_extractor_reads_the_image_document_with_ocr_text_after_the_parsed_text()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);

        await using var stream = File.OpenRead(Path.Combine(Data, "documents", "Cafeteria price list.docx"));
        var content = await desk.Services.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync("sample-tenant", stream, "Cafeteria price list.docx", null, ct);

        Assert.StartsWith("Photo of the cafeteria notice board", content.Text, StringComparison.Ordinal);
        Assert.Contains("--- OCR Extracted Text ---", content.Text, StringComparison.Ordinal);
        Assert.Contains("Coffee | 2.50", content.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task A_relevance_floor_drops_passages_below_it_and_a_floor_above_every_score_makes_the_tool_find_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var desk = await QaDesk.CreateAsync(Options(), ct);
        const string Question = "How many days of annual leave do employees get?";

        async Task<(int Passages, string Result, string Answer)> SearchAsync(double? floor)
        {
            await desk.SetRelevanceFloorAsync(floor, ct);
            var turn = await desk.AskAsync(Question, ct);
            var search = turn.ToolCalls.First(call => call.Name == "search_knowledge_base");
            return (RagToolResults.ParsePassages(search.Result).Count, search.Result, turn.Answer);
        }

        var none = await SearchAsync(null);
        var low = await SearchAsync(0.016);
        var above = await SearchAsync(0.0329);

        Assert.Equal(3, none.Passages);
        Assert.Equal(none.Passages, low.Passages);
        Assert.Equal(0, above.Passages);
        Assert.Contains("No relevant information found", above.Result, StringComparison.Ordinal);
        Assert.Equal(QaPolicy.NotFoundAnswer, above.Answer);

        // Removing the floor restores the original behaviour.
        var restored = await SearchAsync(null);
        Assert.Equal(none.Passages, restored.Passages);
        Assert.Contains("[Employee handbook, section Annual leave, chunk 4]", restored.Answer, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task The_floor_step_is_printed_offline_and_leaves_the_collection_without_a_floor()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct);

        Assert.Equal(0, run.Exit);
        Assert.Contains("== Step 7: Set a relevance floor", run.Output, StringComparison.Ordinal);
        Assert.Contains("0.0329  0", run.Output, StringComparison.Ordinal);
        Assert.Null(QaDesk.SearchConfig.MinScore);
    }
}
