using System.Globalization;
using Lari.AI.Ocr.Tesseract;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.Samples.LgpdScan;

/// <summary>The command-line flow of the sample. <see cref="Program"/> only calls <see cref="RunAsync"/>.</summary>
public static class LgpdScanApp
{
    /// <summary>Variable that acknowledges that document text goes to a hosted provider (personal data processing, possibly an international transfer).</summary>
    public const string AckVariable = "LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER";

    /// <summary>
    /// Runs the scan. Options: <c>--documents &lt;folder&gt;</c>, <c>--out &lt;folder&gt;</c> (default <c>out</c>), <c>--inline</c> with
    /// <c>--allow-raw-to-model</c>, <c>--max-chunks &lt;n&gt;</c>, <c>--max-cost &lt;usd&gt;</c>, <c>--no-ocr</c>, <c>--json</c>,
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
            SampleData.Write(target);
            output.WriteLine("Wrote the synthetic documents.");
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

        var masked = !args.Contains("--inline", StringComparer.Ordinal);
        if (!masked && !args.Contains("--allow-raw-to-model", StringComparer.Ordinal))
        {
            output.WriteLine("Inline mode sends the document text, with every value, to the model. Add --allow-raw-to-model to confirm that you may do that.");
            return 2;
        }

        if (!TryNumber(args, "--max-chunks", out int? maxChunks) || !TryDecimal(args, "--max-cost", out var maxCost))
        {
            output.WriteLine("--max-chunks takes a whole number and --max-cost a decimal number of US dollars.");
            return 2;
        }

        console.Banner("LGPD personal-data scan", mode);
        console.Line(masked
            ? "Privacy: masked (placeholders replace every detected value before the model sees the text)."
            : "Privacy: inline (the model sees the raw text; --allow-raw-to-model was given).");

        var options = new ScanOptions
        {
            DocumentsDirectory = Option(args, "--documents") ?? Path.Combine(data, "documents"),
            MappingPath = Path.Combine(data, "lgpd-mapping.json"),
            OcrFixturesPath = Path.Combine(data, "ocr-fixtures.json"),
            Masked = masked,
            MaxChunks = maxChunks,
            MaxCostUsd = maxCost ?? 1.00m,
            OcrEnabled = !args.Contains("--no-ocr", StringComparer.Ordinal)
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

        if (!Directory.Exists(options.DocumentsDirectory))
        {
            output.WriteLine("The documents folder does not exist.");
            return 2;
        }

        var outDirectory = Option(args, "--out") ?? "out";
        var logPath = Path.Combine(outDirectory, "lgpd-scan.log");
        Directory.CreateDirectory(outDirectory);
        await using var log = new StreamWriter(logPath, append: false);
        var scan = await LgpdScanner.RunAsync(options with { LogWriter = log }, cancellationToken);

        console.Step("Parse and chunk the documents");
        console.Table(
            "files",
            ["File", "Format", "Chunks", "Candidates", "Note"],
            scan.Files.Select(file => (IReadOnlyList<string>)
                [file.File, file.Format, Count(file.Chunks), Count(file.Candidates), file.Note]).ToList());

        console.Step("Review each chunk with the agent");
        console.Line($"Reviewed {scan.ChunksReviewed} chunks; {scan.ChunksWithoutCandidates} had no candidates and were skipped (report_finding needs a candidate id).");
        console.Line($"Estimated cost: {scan.CostUsd.ToString("0.000000", CultureInfo.InvariantCulture)} USD ({(mode.IsReal ? "configured prices" : "illustrative prices")}).");
        if (scan.StoppedReason is not null)
        {
            console.Line(scan.StoppedReason);
        }

        ReportWriter.Write(scan, outDirectory);
        var findings = scan.Findings.Findings;
        console.Step("Report");
        console.Line($"Findings: {findings.Count} ({string.Join(", ", LgpdMapping.Severities.Reverse().Select(severity => $"{severity} {findings.Count(finding => finding.Severity == severity)}"))}).");
        console.Table(
            "findings",
            ["Id", "File", "Chunk", "Page", "Category", "Tier", "Confidence", "Severity", "Reference"],
            findings.Select((finding, index) => (IReadOnlyList<string>)
            [
                $"f{index + 1:000}", finding.File, Count(finding.ChunkIndex), finding.Page ?? "-", finding.Category, finding.Tier,
                EvaluationRow.Format(finding.Confidence), finding.Severity, finding.LgpdReference
            ]).ToList());
        console.Line("Wrote lgpd-report.json, lgpd-report.md and lgpd-scan.log.");

        console.Step("Evaluate against the fixture");
        var expectedPath = Path.Combine(data, "expected-findings.json");
        if (File.Exists(expectedPath) && Directory.Exists(Path.Combine(data, "documents")) && Path.GetFullPath(options.DocumentsDirectory) == Path.GetFullPath(Path.Combine(data, "documents")))
        {
            var evaluator = Evaluator.Load(expectedPath);
            var rows = evaluator.Evaluate(findings, scan.Files.Where(file => !file.Note.StartsWith("failed", StringComparison.Ordinal)).Select(file => file.File));
            console.Table(
                "evaluation",
                ["Category", "TP", "FP", "FN", "Precision", "Recall", "F1"],
                rows.Select(row => (IReadOnlyList<string>)
                [
                    row.Category, Count(row.TruePositives), Count(row.FalsePositives), Count(row.FalseNegatives),
                    EvaluationRow.Format(row.Precision), EvaluationRow.Format(row.Recall), EvaluationRow.Format(row.F1)
                ]).ToList());
            console.Line(mode.IsReal
                ? "In real mode these scores measure the model against the fixture."
                : "Offline the scripted agent and the detector score 1.00 by construction: this proves the plumbing, not a model.");
        }
        else
        {
            console.Line("No expectations for this folder: nothing to evaluate.");
        }

        console.Line();
        console.Line("Screening aid only: not legal advice and not a compliance determination. A lawyer or the data protection officer decides.");
        console.Result("findings", findings.Count);
        console.WriteResults();
        return 0;
    }

    private static (ScanOptions? Options, int ExitCode) RealMode(
        SampleMode mode, Func<string, string?> environment, TextWriter output, ScanOptions options)
    {
        output.WriteLine("Real mode sends chunk text to a hosted model: that is processing of personal data and may be an international transfer (LGPD art. 33).");
        output.WriteLine("A local OpenAI-compatible model is the recommended choice for real documents; see the guide.");
        if (!mode.TryConfirmCost(output))
        {
            return (null, 3);
        }

        if (environment(AckVariable) != "1")
        {
            output.WriteLine($"Set {AckVariable}=1 to confirm that you may send this text to the provider and region you use.");
            return (null, 3);
        }

        var key = environment("OPENROUTER_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            output.WriteLine("Real mode needs OPENROUTER_API_KEY in the environment (enter it with the secure prompt, never on a command line).");
            return (null, 1);
        }

        if (!decimal.TryParse(environment("LARI_SAMPLE_PRICE_INPUT_PER_MILLION"), NumberStyles.Number, CultureInfo.InvariantCulture, out var input)
            || !decimal.TryParse(environment("LARI_SAMPLE_PRICE_OUTPUT_PER_MILLION"), NumberStyles.Number, CultureInfo.InvariantCulture, out var outputPrice))
        {
            output.WriteLine("Real mode needs LARI_SAMPLE_PRICE_INPUT_PER_MILLION and LARI_SAMPLE_PRICE_OUTPUT_PER_MILLION (US dollars) so that --max-cost can be enforced.");
            return (null, 1);
        }

        var openRouter = new OpenRouterOptions { ApiKey = key };
        if (environment("OPENROUTER_MODEL") is { Length: > 0 } model)
        {
            openRouter.Model = model;
        }

        if (environment("OPENROUTER_BASE_URL") is { Length: > 0 } baseUrl)
        {
            openRouter.BaseUrl = baseUrl;
        }

        Lari.AI.Core.Documents.Ports.IOcrService? ocr = null;
        var tessdata = environment("LARI_SAMPLE_TESSDATA");
        if (!string.IsNullOrWhiteSpace(tessdata))
        {
            ocr = new TesseractOcrService(Options.Create(new TesseractOptions { DataPath = tessdata, Language = environment("LARI_SAMPLE_OCR_LANGUAGE") ?? "por" }));
        }

        return (options with
        {
            ChatClient = new OpenRouterChatClient(openRouter),
            ModelId = openRouter.Model,
            InputPricePerMillion = input,
            OutputPricePerMillion = outputPrice,
            Ocr = ocr,
            OcrEnabled = ocr is not null && options.OcrEnabled
        }, 0);
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static bool TryNumber(string[] args, string name, out int? value)
    {
        value = null;
        if (Option(args, name) is not { } text)
        {
            return !args.Contains(name, StringComparer.Ordinal);
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryDecimal(string[] args, string name, out decimal? value)
    {
        value = null;
        if (Option(args, name) is not { } text)
        {
            return !args.Contains(name, StringComparer.Ordinal);
        }

        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return false;
        }

        value = parsed;
        return true;
    }
}
