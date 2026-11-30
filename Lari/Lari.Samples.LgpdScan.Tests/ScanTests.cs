using System.Text.Json;
using Lari.Samples.Common;
using Lari.Samples.LgpdScan;
using Microsoft.Extensions.AI;

namespace Lari.Samples.LgpdScan.Tests;

public sealed class ScanTests
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");

    private static ScanOptions Options() => new()
    {
        DocumentsDirectory = Path.Combine(Data, "documents"),
        MappingPath = Path.Combine(Data, "lgpd-mapping.json"),
        OcrFixturesPath = Path.Combine(Data, "ocr-fixtures.json"),
        CaptureAudit = true
    };

    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "lari-samples-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static async Task<(int Exit, string Output, string Out)> RunAppAsync(string[] extraArgs, CancellationToken ct, Func<string, string?>? env = null)
    {
        var folder = TempFolder();
        var writer = new StringWriter();
        var exit = await LgpdScanApp.RunAsync([.. extraArgs, "--out", folder], writer, env ?? (_ => null), cancellationToken: ct);
        return (exit, writer.ToString(), folder);
    }

    private static string AllFixtureText(ScanResult scan) => string.Join('\n', scan.Store.Chunks.Select(chunk => chunk.Text));

    [Fact(Timeout = 120000)]
    public async Task The_offline_run_prints_the_summary_writes_both_reports_and_is_identical_on_a_second_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await RunAppAsync([], ct);
        var second = await RunAppAsync([], ct);

        Assert.Equal(0, first.Exit);
        Assert.Contains("Mode: offline", first.Output);
        Assert.Contains("Privacy: masked", first.Output);
        Assert.Contains("Findings: 26 (critical 2, high 2, medium 10, low 12).", first.Output);
        Assert.Contains("Screening aid only", first.Output);
        Assert.Equal(first.Output, second.Output);
        foreach (var name in new[] { "lgpd-report.json", "lgpd-report.md" })
        {
            Assert.Equal(await File.ReadAllTextAsync(Path.Combine(first.Out, name), ct), await File.ReadAllTextAsync(Path.Combine(second.Out, name), ct));
        }
    }

    [Fact(Timeout = 120000)]
    public async Task Every_category_is_found_in_a_fixture_and_every_format_is_parsed_with_the_image_read_only_through_ocr()
    {
        var ct = TestContext.Current.CancellationToken;
        var scan = await LgpdScanner.RunAsync(Options(), ct);

        Assert.Equal(PersonalDataDetector.Categories.Order(), scan.Findings.Findings.Select(f => f.Category).Distinct().Order());
        Assert.Equal(["DOCX", "MD", "PDF", "TXT", "XLSX"], scan.Files.Select(file => file.Format).Distinct().Order());
        var scanned = Assert.Single(scan.Files, file => file.File == "scan-attachment.docx");
        Assert.Equal("OCR text added", scanned.Note);
        Assert.Contains(scan.Findings.Findings, f => f.File == "scan-attachment.docx" && f.Category == "cpf");
        Assert.All(scan.Files, file => Assert.True(file.Chunks > 0, file.File));
    }

    [Fact(Timeout = 120000)]
    public async Task With_the_ocr_module_disabled_the_image_contributes_nothing_and_the_metadata_says_so()
    {
        var ct = TestContext.Current.CancellationToken;
        var scan = await LgpdScanner.RunAsync(Options() with { OcrEnabled = false }, ct);

        var scanned = Assert.Single(scan.Files, file => file.File == "scan-attachment.docx");
        Assert.Equal("OCR skipped_module_disabled", scanned.Note);
        Assert.DoesNotContain(scan.Findings.Findings, f => f.File == "scan-attachment.docx");
    }

    [Fact(Timeout = 120000)]
    public async Task The_evaluator_scores_one_for_every_category_and_notices_a_removed_pattern()
    {
        var ct = TestContext.Current.CancellationToken;
        var evaluator = Evaluator.Load(Path.Combine(Data, "expected-findings.json"));

        var scan = await LgpdScanner.RunAsync(Options(), ct);
        var rows = evaluator.Evaluate(scan.Findings.Findings);
        var degraded = await LgpdScanner.RunAsync(Options() with { Detector = new PersonalDataDetector(["phone"]) }, ct);
        var degradedRows = evaluator.Evaluate(degraded.Findings.Findings);

        Assert.True(Evaluator.IsPerfect(rows));
        Assert.All(rows, row => Assert.Equal("1.00", EvaluationRow.Format(row.F1)));
        Assert.False(Evaluator.IsPerfect(degradedRows));
        Assert.Equal("0.00", EvaluationRow.Format(degradedRows.Single(row => row.Category == "phone").Recall));
        Assert.Equal("1.00", EvaluationRow.Format(degradedRows.Single(row => row.Category == "email").F1));
    }

    [Fact(Timeout = 120000)]
    public void The_evaluator_counts_a_reported_decoy_as_a_false_positive()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var evaluator = Evaluator.Load(Path.Combine(Data, "expected-findings.json"));
        var decoy = new Finding("customer-record.txt", 0, null, null, 0, 1, "cpf", "format_only", 2, 0.7, "medium", "Art. 5, I", "x", "x");

        var rows = evaluator.Evaluate([decoy]);

        Assert.Equal(1, rows.Single(row => row.Category == "cpf").FalsePositives);
        Assert.Equal(1, rows.Single(row => row.Category == "cpf").TruePositives + rows.Single(row => row.Category == "cpf").FalsePositives);
    }

    [Fact(Timeout = 120000)]
    public async Task No_raw_value_of_the_fixtures_reaches_the_console_the_reports_the_logs_the_tool_arguments_the_events_or_the_model()
    {
        var ct = TestContext.Current.CancellationToken;
        var evaluator = Evaluator.Load(Path.Combine(Data, "expected-findings.json"));
        var folder = TempFolder();
        var output = new StringWriter();
        var scan = await LgpdScanner.RunAsync(Options(), ct);
        Assert.Equal(0, await LgpdScanApp.RunAsync(["--out", folder], output, _ => null, cancellationToken: ct));
        ReportWriter.Write(scan, folder);
        var reports = await File.ReadAllTextAsync(Path.Combine(folder, "lgpd-report.json"), ct) + await File.ReadAllTextAsync(Path.Combine(folder, "lgpd-report.md"), ct)
            + await File.ReadAllTextAsync(Path.Combine(folder, "lgpd-scan.log"), ct);
        var channels = new Dictionary<string, string>
        {
            ["console"] = output.ToString(),
            ["reports and log file"] = reports,
            ["raw log lines"] = string.Join('\n', scan.Audit!.LogLines),
            ["tool arguments"] = string.Join('\n', scan.Audit.ToolArguments),
            ["run events"] = string.Join('\n', scan.Audit.Events),
            ["messages to the model"] = string.Join('\n', scan.Audit.Chat!.Requests.Select(request => request.AllText))
        };

        Assert.NotEmpty(evaluator.Values);
        foreach (var (channel, text) in channels)
        {
            Assert.NotEmpty(text);
            foreach (var value in evaluator.Values)
            {
                Assert.False(text.Contains(value, StringComparison.OrdinalIgnoreCase), $"'{value}' reached the {channel}.");
            }
        }

        Assert.True(scan.Audit.Chat.NeverReceived("123.456.789-00"));
    }

    [Fact(Timeout = 120000)]
    public async Task The_value_list_matches_the_fixtures_and_nothing_in_them_can_belong_to_a_real_person()
    {
        var ct = TestContext.Current.CancellationToken;
        var evaluator = Evaluator.Load(Path.Combine(Data, "expected-findings.json"));
        var scan = await LgpdScanner.RunAsync(Options(), ct);
        var text = AllFixtureText(scan);
        var detector = new PersonalDataDetector();

        Assert.All(evaluator.Values, value => Assert.Contains(value, text, StringComparison.Ordinal));
        foreach (var chunk in scan.Store.Chunks)
        {
            foreach (var entry in chunk.Candidates)
            {
                var value = chunk.ValueOf(entry);
                switch (entry.Candidate.Category)
                {
                    case "cpf":
                    case "cnpj":
                        Assert.Equal(PersonalDataDetector.FormatOnly, entry.Candidate.Tier);
                        break;
                    case "email":
                        Assert.Matches(@"@(example\.com|example\.org|example\.test)$", value);
                        break;
                    case "secret":
                        Assert.Contains("lari_demo_", value, StringComparison.Ordinal);
                        break;
                    case "address" when char.IsDigit(value[0]):
                        Assert.Equal("00000-000", value);
                        break;
                }
            }
        }

        Assert.NotNull(detector);
    }

    [Fact(Timeout = 120000)]
    public async Task A_value_repeated_by_chunk_overlap_is_one_finding()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = TempFolder();
        await File.WriteAllTextAsync(
            Path.Combine(folder, "overlap.txt"),
            "Intro line about the customer account and the onboarding steps.\n\nCPF: 123.456.789-00\n\nClosing line about the customer account and the follow-up steps.\n",
            ct);

        var scan = await LgpdScanner.RunAsync(
            Options() with { DocumentsDirectory = folder, MaxTokensPerChunk = 30, OverlapTokens = 12 }, ct);

        var chunksWithValue = scan.Store.Chunks.Count(chunk => chunk.Candidates.Any(entry => chunk.ValueOf(entry) == "123.456.789-00"));
        var texts = string.Join(" || ", scan.Store.Chunks.Select(chunk => chunk.Text.Replace("\n", "~", StringComparison.Ordinal)));
        Assert.True(chunksWithValue >= 2, $"the value is in {chunksWithValue} chunk(s); chunks: {texts}");
        var finding = Assert.Single(scan.Findings.Findings);
        Assert.Equal("cpf", finding.Category);
    }

    [Fact(Timeout = 120000)]
    public async Task Max_chunks_and_max_cost_stop_the_scan_with_a_message_and_a_partial_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var chunks = await RunAppAsync(["--max-chunks", "2"], ct);
        var cost = await RunAppAsync(["--max-cost", "0.0000001"], ct);

        Assert.Contains("Stopped after 2 chunks (--max-chunks 2); the report is partial.", chunks.Output);
        Assert.Contains("(--max-cost); the report is partial.", cost.Output);
        using var partial = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(chunks.Out, "lgpd-report.json"), ct));
        Assert.True(partial.RootElement.GetProperty("partial").GetBoolean());
        Assert.Equal(2, partial.RootElement.GetProperty("summary").GetProperty("chunksReviewed").GetInt32());
        Assert.True(partial.RootElement.GetProperty("summary").GetProperty("findings").GetInt32() < 26);
    }

    [Fact(Timeout = 120000)]
    public async Task The_report_carries_the_disclaimer_the_mapping_version_and_the_severity_and_reference_summaries()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct);

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run.Out, "lgpd-report.json"), ct));
        var root = report.RootElement;
        Assert.Contains("not legal advice", root.GetProperty("disclaimer").GetString(), StringComparison.Ordinal);
        Assert.Equal("indicative-0.1", root.GetProperty("mappingVersion").GetString());
        var severities = root.GetProperty("summary").GetProperty("bySeverity");
        Assert.Equal(2, severities.GetProperty("critical").GetInt32());
        Assert.Equal(2, severities.GetProperty("high").GetInt32());
        var references = root.GetProperty("summary").GetProperty("byReference");
        Assert.Equal(22, references.GetProperty("Art. 5, I").GetInt32());
        Assert.Equal(2, references.GetProperty("Art. 46").GetInt32());
        Assert.Equal(3, root.GetProperty("nextSteps").GetArrayLength());
        var markdown = await File.ReadAllTextAsync(Path.Combine(run.Out, "lgpd-report.md"), ct);
        Assert.Contains("| Severity | Findings |", markdown, StringComparison.Ordinal);
        Assert.Contains("Art. 33", markdown, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task Findings_carry_the_page_of_pdf_and_workbook_chunks_and_the_section_of_headed_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var scan = await LgpdScanner.RunAsync(Options(), ct);

        Assert.All(scan.Findings.Findings.Where(f => f.File == "incident-report.pdf"), f => Assert.Matches(@"^[12](-2)?$", f.Page));
        Assert.All(scan.Findings.Findings.Where(f => f.File == "payroll-export.xlsx"), f => Assert.Matches(@"^[12](-2)?$", f.Page));
        Assert.All(scan.Findings.Findings.Where(f => f.File == "customer-record.txt"), f => Assert.Null(f.Page));
        Assert.Contains(scan.Findings.Findings, f => f.File == "integration-notes.md" && f.Section == "Supplier");
    }

    [Fact(Timeout = 120000)]
    public async Task Inline_mode_is_refused_without_the_confirmation_flag_and_sends_raw_text_with_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var refused = await RunAppAsync(["--inline"], ct);
        var allowed = await RunAppAsync(["--inline", "--allow-raw-to-model"], ct);

        Assert.Equal(2, refused.Exit);
        Assert.Contains("--allow-raw-to-model", refused.Output);
        Assert.DoesNotContain("== Step 1", refused.Output);
        Assert.Equal(0, allowed.Exit);
        Assert.Contains("Privacy: inline", allowed.Output);
        var scan = await LgpdScanner.RunAsync(Options() with { Masked = false }, ct);
        Assert.False(scan.Audit!.Chat!.NeverReceived("123.456.789-00"));
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_the_acknowledgement_and_the_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        var noCost = await RunAppAsync([], ct, name => name == "LARI_SAMPLE_MODE" ? "real" : null);
        var noAck = await RunAppAsync([], ct, name => name switch { "LARI_SAMPLE_MODE" => "real", "LARI_SAMPLE_CONFIRM_COST" => "1", _ => null });
        var noKey = await RunAppAsync([], ct, name => name switch
        {
            "LARI_SAMPLE_MODE" => "real",
            "LARI_SAMPLE_CONFIRM_COST" => "1",
            "LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER" => "1",
            _ => null
        });
        var noPrice = await RunAppAsync([], ct, name => name switch
        {
            "LARI_SAMPLE_MODE" => "real",
            "LARI_SAMPLE_CONFIRM_COST" => "1",
            "LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER" => "1",
            "OPENROUTER_API_KEY" => "not-a-real-key",
            _ => null
        });

        Assert.Equal(3, noCost.Exit);
        Assert.Equal(3, noAck.Exit);
        Assert.Contains("LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER=1", noAck.Output);
        Assert.Equal(1, noKey.Exit);
        Assert.Contains("OPENROUTER_API_KEY", noKey.Output);
        Assert.Equal(1, noPrice.Exit);
        Assert.Contains("LARI_SAMPLE_PRICE_INPUT_PER_MILLION", noPrice.Output);
        Assert.All(new[] { noCost, noAck, noKey, noPrice }, run => Assert.DoesNotContain("== Step 1", run.Output));
    }

    [Fact(Timeout = 120000)]
    public async Task Offline_mode_ignores_a_key_in_the_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await RunAppAsync([], ct, name => name == "OPENROUTER_API_KEY" ? "never-used" : null);

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain("never-used", run.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task A_rejected_report_finding_is_an_ordinary_tool_error_and_the_run_still_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var chat = new ScriptedChatClient().Then(
            ScriptStep.ToolCall("detect_personal_data", new Dictionary<string, object?> { ["chunkId"] = "c0001" }),
            ScriptStep.ToolCall("report_finding", new Dictionary<string, object?>
            {
                ["chunkId"] = "c0001", ["candidateId"] = "c0001-1", ["category"] = "cpf", ["confidence"] = 5,
                ["severity"] = "medium", ["lgpdReference"] = "Art. 5, I", ["rationale"] = "A rationale."
            }),
            ScriptStep.Text("done"));
        var folder = TempFolder();
        await File.WriteAllTextAsync(Path.Combine(folder, "one.txt"), "CPF: 123.456.789-00\n", ct);

        var scan = await LgpdScanner.RunAsync(Options() with { DocumentsDirectory = folder, ChatClient = chat }, ct);

        Assert.Empty(scan.Findings.Findings);
        Assert.Contains(scan.Audit!.Events, evt => evt.Contains("Confidence must be between 0 and 1", StringComparison.Ordinal) && evt.Contains("ToolCallCompleted", StringComparison.Ordinal));
        Assert.Contains(scan.Audit.Events, evt => evt.Contains("RunCompleted", StringComparison.Ordinal));
    }

    [Fact(Timeout = 120000)]
    public void The_typed_tool_rejects_an_unknown_category_a_bad_confidence_an_unknown_candidate_and_a_quoted_value()
    {
        var ct = TestContext.Current.CancellationToken;
        var mapping = LgpdMapping.Load(Path.Combine(Data, "lgpd-mapping.json"));
        var store = new ChunkStore(new PersonalDataDetector());
        var chunk = store.Add("file.txt", 0, "Customer CPF: 123.456.789-00 and phone +55 11 91234-5678.", null);
        var collector = new FindingCollector();
        var tools = new LgpdTools(store, collector, mapping);
        var candidate = chunk.Candidates[0].Id;
        ct.ThrowIfCancellationRequested();

        string Call(string category = "cpf", double confidence = 0.7, string candidateId = "", string rationale = "A taxpayer number in a customer note.", string chunkId = "")
            => tools.ReportFinding(chunkId.Length == 0 ? chunk.Id : chunkId, candidateId.Length == 0 ? candidate : candidateId, category, confidence, "medium", "Art. 5, I", rationale);

        Assert.Throws<ArgumentException>(() => Call(category: "passport"));
        Assert.Throws<ArgumentException>(() => Call(category: "phone"));
        Assert.Throws<ArgumentException>(() => Call(confidence: 1.5));
        Assert.Throws<ArgumentException>(() => Call(confidence: -0.1));
        Assert.Throws<ArgumentException>(() => Call(candidateId: "c0001-99"));
        Assert.Throws<ArgumentException>(() => Call(chunkId: "c9999"));
        Assert.Throws<ArgumentException>(() => Call(rationale: "It is 123.456.789-00 in the note."));
        Assert.Throws<ArgumentException>(() => Call(rationale: "Digits 12345678900 appear."));
        Assert.Throws<ArgumentException>(() => tools.ReportFinding(chunk.Id, candidate, "cpf", 0.7, "extreme", "Art. 5, I", "x"));
        Assert.Throws<ArgumentException>(() => tools.ReportFinding(chunk.Id, candidate, "cpf", 0.7, "medium", "Art. 99", "x"));
        Assert.Empty(collector.Findings);

        Assert.Equal("recorded", Call());
        Assert.StartsWith("duplicate", Call(), StringComparison.Ordinal);
        Assert.Single(collector.Findings);
    }

    [Fact(Timeout = 120000)]
    public void The_rejection_message_does_not_echo_the_value_it_rejected()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var mapping = LgpdMapping.Load(Path.Combine(Data, "lgpd-mapping.json"));
        var store = new ChunkStore(new PersonalDataDetector());
        var chunk = store.Add("file.txt", 0, "Customer CPF: 123.456.789-00.", null);
        var tools = new LgpdTools(store, new FindingCollector(), mapping);

        var error = Assert.Throws<ArgumentException>(
            () => tools.ReportFinding(chunk.Id, chunk.Candidates[0].Id, "cpf", 0.7, "medium", "Art. 5, I", "This is 123.456.789-00."));

        Assert.DoesNotContain("123.456", error.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void The_detect_tool_returns_masked_excerpts_and_never_a_value()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var mapping = LgpdMapping.Load(Path.Combine(Data, "lgpd-mapping.json"));
        var store = new ChunkStore(new PersonalDataDetector());
        var chunk = store.Add("file.txt", 0, "Customer CPF: 123.456.789-00, mail maria@example.com.", null);
        var tools = new LgpdTools(store, new FindingCollector(), mapping);

        var result = tools.DetectPersonalData(chunk.Id);

        Assert.DoesNotContain("123.456", result, StringComparison.Ordinal);
        Assert.DoesNotContain("maria@", result, StringComparison.Ordinal);
        Assert.Contains("[CPF]", result, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => tools.DetectPersonalData("nope"));
    }

    [Fact(Timeout = 120000)]
    public void The_mapping_has_a_valid_entry_for_every_category()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var mapping = LgpdMapping.Load(Path.Combine(Data, "lgpd-mapping.json"));

        Assert.All(PersonalDataDetector.Categories, category => Assert.Contains(category, mapping.Classes.Keys));
        Assert.Equal("Art. 46", mapping.Classes["secret"].Reference);
        Assert.Equal("critical", mapping.Classes["secret"].Severity);
        Assert.Equal("high", mapping.Classes["health"].Severity);
    }
}
