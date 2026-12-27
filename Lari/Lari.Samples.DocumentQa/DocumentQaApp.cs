using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Ocr.Tesseract;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.Samples.DocumentQa;

/// <summary>One expected answer of <c>data/answers.json</c>.</summary>
/// <param name="Id">A short id.</param>
/// <param name="Question">The question.</param>
/// <param name="MustContain">Text the answer must contain.</param>
/// <param name="MustNotContain">Text the answer must not contain.</param>
/// <param name="Sources">The documents (and page, when expected) a citation must point to.</param>
/// <param name="NotFound">True when the answer must be a refusal that cites nothing.</param>
public sealed record ExpectedAnswer(
    string Id, string Question, IReadOnlyList<string> MustContain, IReadOnlyList<string> MustNotContain, IReadOnlyList<ExpectedSource> Sources, bool NotFound);

/// <summary>A document an answer must cite, and optionally the page and the section.</summary>
/// <param name="Title">The document title.</param>
/// <param name="Page">The page the citation must include, or null.</param>
/// <param name="Section">The section path the citation must name (<c>section S</c>), or null.</param>
public sealed record ExpectedSource(string Title, string? Page, string? Section = null);

/// <summary>The command-line flow of the sample. <see cref="Program"/> only calls <see cref="RunAsync"/>.</summary>
public static class DocumentQaApp
{
    /// <summary>Reads <c>answers.json</c>.</summary>
    public static IReadOnlyList<ExpectedAnswer> LoadAnswers(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateArray().Select(item => new ExpectedAnswer(
            item.GetProperty("id").GetString() ?? string.Empty,
            item.GetProperty("question").GetString() ?? string.Empty,
            Strings(item, "mustContain"),
            Strings(item, "mustNotContain"),
            item.TryGetProperty("sources", out var sources)
                ? sources.EnumerateArray().Select(source => new ExpectedSource(
                    source.GetProperty("title").GetString() ?? string.Empty,
                    source.TryGetProperty("page", out var page) ? page.GetString() : null,
                    source.TryGetProperty("section", out var section) ? section.GetString() : null)).ToList()
                : [],
            item.TryGetProperty("notFound", out var notFound) && notFound.GetBoolean())).ToList();

        static IReadOnlyList<string> Strings(JsonElement element, string name)
            => element.TryGetProperty(name, out var array) ? array.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList() : [];
    }

    /// <summary>
    /// Runs the sample. Options: <c>--documents &lt;folder&gt;</c>, <c>--strategy markdown|semantic</c> (chunking of the collection),
    /// <c>--no-ocr</c> (the collection tenant has no <c>tesseract</c> module), <c>--json</c>, <c>--write-sample-data &lt;folder&gt;</c>.
    /// Exit codes: 0 done, 1 missing real-mode setting, 2 bad arguments, 3 not confirmed.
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

        var strategy = Option(args, "--strategy") switch
        {
            null or "markdown" => ChunkingStrategyKind.MarkdownAware,
            "semantic" => ChunkingStrategyKind.SemanticSimilarity,
            _ => (ChunkingStrategyKind?)null
        };
        if (strategy is null)
        {
            output.WriteLine("--strategy takes markdown or semantic.");
            return 2;
        }

        console.Banner("Document question answering with OCR and citations", mode);
        IChatClient? chat = null;
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null;
        IOcrService? ocr = null;
        var dimensions = BagOfWordsEmbeddingGenerator.Dimensions;
        var modelId = "scripted-model";
        if (mode.IsReal)
        {
            output.WriteLine("Real mode sends the documents (as embedding requests) and every question to OpenRouter. The documents are synthetic.");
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
            if (environment("LARI_SAMPLE_TESSDATA") is { Length: > 0 } tessdata)
            {
                ocr = new TesseractOcrService(Options.Create(new TesseractOptions { DataPath = tessdata, Language = environment("LARI_SAMPLE_OCR_LANGUAGE") ?? "eng" }));
            }
        }

        var documents = Option(args, "--documents") ?? Path.Combine(data, "documents");
        if (!Directory.Exists(documents))
        {
            output.WriteLine("The documents folder does not exist.");
            return 2;
        }

        await using var desk = await QaDesk.CreateAsync(
            new QaDeskOptions
            {
                DocumentsDirectory = documents,
                OcrFixturesPath = Path.Combine(data, "ocr-fixtures.json"),
                Ocr = ocr,
                OcrEnabled = !args.Contains("--no-ocr", StringComparer.Ordinal) && (!mode.IsReal || ocr is not null),
                ChatClient = chat,
                EmbeddingGenerator = embeddings,
                EmbeddingDimensions = dimensions,
                ModelId = modelId,
                Strategy = strategy.Value
            },
            cancellationToken);

        await OcrStepAsync(console, desk, documents, cancellationToken);
        IngestStep(console, desk);
        await ChunkingStepAsync(console, desk, documents, cancellationToken);
        await FailureStepAsync(console, desk, cancellationToken);
        await QuestionStepAsync(console, desk, Path.Combine(data, "answers.json"), cancellationToken);
        CheckerStep(console);
        if (!mode.IsReal)
        {
            await FloorStepAsync(console, desk, cancellationToken);
        }

        console.Line();
        console.Line("Done.");
        console.WriteResults();
        return 0;
    }

    private static async Task OcrStepAsync(SampleConsole console, QaDesk desk, string documents, CancellationToken cancellationToken)
    {
        console.Step("Extract the image document with OCR off and on");
        var path = Path.Combine(documents, "Cafeteria price list.docx");
        if (!File.Exists(path))
        {
            console.Line("This folder has no 'Cafeteria price list.docx'.");
            return;
        }

        var extractor = desk.Services.GetRequiredService<IDocumentContentExtractor>();
        var rows = new List<IReadOnlyList<string>>();
        foreach (var (label, tenant) in new[] { ("tesseract disabled", QaDesk.TenantWithoutOcr), ("tesseract enabled", SampleHostDefaults.TenantId) })
        {
            await using var stream = File.OpenRead(path);
            var content = await extractor.ExtractAsync(tenant, stream, "Cafeteria price list.docx", null, cancellationToken);
            var metadata = content.Metadata is not null && content.Metadata.TryGetValue("ocr", out var ocr) ? $"ocr = {ocr}" : "-";
            // The extracted text uses LF on every platform, so the number is the same on Windows and Linux.
            rows.Add([label, content.Text.Length.ToString(CultureInfo.InvariantCulture), metadata, content.Text.Contains("Coffee", StringComparison.Ordinal) ? "yes" : "no"]);
        }

        console.Table("ocr", ["Tenant setting", "Text characters", "Metadata", "Price list in text"], rows);
    }

    private static void IngestStep(SampleConsole console, QaDesk desk)
    {
        console.Step("Ingest the documents");
        console.Table(
            "documents",
            ["Document", "Format", "Chunks", "Pages", "Result"],
            desk.Ingested.Select(file => (IReadOnlyList<string>)
            [
                Path.GetFileNameWithoutExtension(file.FileName),
                Path.GetExtension(file.FileName).TrimStart('.').ToUpperInvariant(),
                file.ChunkCount.ToString(CultureInfo.InvariantCulture),
                file.PageCount == 0 ? "-" : file.PageCount.ToString(CultureInfo.InvariantCulture),
                file.Succeeded ? "indexed" : $"failed ({file.ErrorCode})"
            ]).ToList());
        console.Line($"Indexed {desk.Ingested.Count(file => file.Succeeded)} documents, {desk.Ingested.Sum(file => file.ChunkCount)} chunks.");
        console.Result("chunks", desk.Ingested.Sum(file => file.ChunkCount));
    }

    private static async Task ChunkingStepAsync(SampleConsole console, QaDesk desk, string documents, CancellationToken cancellationToken)
    {
        console.Step("Compare chunking strategies on the long document");
        var path = Path.Combine(documents, "Employee handbook.docx");
        if (!File.Exists(path))
        {
            console.Line("This folder has no 'Employee handbook.docx'.");
            return;
        }

        await using var stream = File.OpenRead(path);
        var content = await desk.Services.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync(SampleHostDefaults.TenantId, stream, "Employee handbook.docx", null, cancellationToken);
        var text = content.Text;
        var factory = desk.Services.GetRequiredService<IChunkerFactory>();
        var rows = new List<IReadOnlyList<string>>();
        var strategies = new (string Label, ChunkingOptions Options)[]
        {
            ("MarkdownAware", new ChunkingOptions { Strategy = ChunkingStrategyKind.MarkdownAware, MaxTokensPerChunk = 45 }),
            ("Semantic (percentile 0.85)", new ChunkingOptions { Strategy = ChunkingStrategyKind.SemanticSimilarity, MaxTokensPerChunk = 45, SemanticBreakpointPercentile = 0.85 }),
            ("Semantic (percentile 0.50)", new ChunkingOptions { Strategy = ChunkingStrategyKind.SemanticSimilarity, MaxTokensPerChunk = 45, SemanticBreakpointPercentile = 0.50 })
        };
        foreach (var (label, chunking) in strategies)
        {
            var chunker = factory.Create(chunking, SampleHostDefaults.TenantId);
            var chunks = (await chunker.ChunkAsync(text, 45, 0, cancellationToken)).ToList();
            rows.Add([label, chunks.Count.ToString(CultureInfo.InvariantCulture), chunks.Count(chunk => chunk.Metadata?.ContainsKey("charStart") == true).ToString(CultureInfo.InvariantCulture)]);
        }

        console.Table("chunking", ["Strategy", "Chunks", "With character offsets"], rows);
        console.Line("The semantic strategy splits where neighbouring sentences differ most and keeps no Markdown block metadata. Both record the character range of a chunk, which is how a chunk gets its pages.");
    }

    private static async Task FailureStepAsync(SampleConsole console, QaDesk desk, CancellationToken cancellationToken)
    {
        console.Step("Refuse what cannot be ingested");
        var settings = desk.Services.GetRequiredService<IRagImportSettingsStore>();
        await settings.UpsertAsync(RagImportSettings.CreateDefault(SampleHostDefaults.TenantId) with { MaxFileSizeMb = 1 }, cancellationToken);
        try
        {
            var results = await SampleIngest.IngestAsync(
                desk.Services,
                desk.Collection,
                [
                    new SampleFile("Corrupt notes.docx", System.Text.Encoding.UTF8.GetBytes("this is not an Office document")),
                    new SampleFile("Expanding notes.docx", SampleData.ZipBombDocx()),
                    new SampleFile("Photo.png", SampleDocumentFactory.Png("photo")),
                    new SampleFile("Big notes.txt", SampleData.LargeText(1.2))
                ],
                cancellationToken: cancellationToken);
            console.Table(
                "failures",
                ["File", "Result", "Meaning"],
                results.Select(file => (IReadOnlyList<string>)[file.FileName, file.ErrorCode ?? "indexed", Explain(file.ErrorCode)]).ToList());
        }
        finally
        {
            await settings.UpsertAsync(RagImportSettings.CreateDefault(SampleHostDefaults.TenantId), CancellationToken.None);
        }
    }

    private static string Explain(string? code) => code switch
    {
        "document_malformed" => "not a valid document; the parser's message is not shown",
        "archive_rejected" => "the archive guard refused an archive that expands far beyond its size",
        "empty_document" => "no text found (a standalone image needs OCR or a vision model)",
        "file_too_large" => "above the 1 MB limit this tenant sets for an import",
        _ => string.Empty
    };

    private static async Task QuestionStepAsync(SampleConsole console, QaDesk desk, string answersPath, CancellationToken cancellationToken)
    {
        console.Step("Ask the handbook");
        var first = true;
        foreach (var expected in LoadAnswers(answersPath))
        {
            if (!first)
            {
                console.Line();
            }

            first = false;
            var turn = await desk.AskAsync(expected.Question, cancellationToken);
            console.Line($"Q: {turn.Question}");
            foreach (var call in turn.ToolCalls)
            {
                console.Line($"  tool {call.Name} -> {Summarize(call)}");
            }

            console.Line($"A: {turn.Answer}");
            console.Line($"  citations: {Describe(turn.Check)}");
        }
    }

    /// <summary>The floors of the floor step. Fused scores of two sources are at most 2 / 61 (0.0328); 0.0329 is above every result.</summary>
    public static readonly double?[] Floors = [null, 0.016, 0.03, 0.0329];

    private static async Task FloorStepAsync(SampleConsole console, QaDesk desk, CancellationToken cancellationToken)
    {
        console.Step("Set a relevance floor");
        console.Line("The collection's search configuration gets MinScore (HybridSearchConfig.MinScore): passages whose final score is lower are dropped before the tool answers. Here the final score is a reciprocal rank fusion score, at most 2 / 61 = 0.0328.");
        var questions = new[] { "What is the policy on pets in the office?", "How many days of annual leave do employees get?" };
        var rows = new List<IReadOnlyList<string>>();
        var lastAnswers = new List<string>();
        foreach (var minScore in Floors)
        {
            await desk.SetRelevanceFloorAsync(minScore, cancellationToken);
            var cells = new List<string> { minScore is null ? "none" : minScore.Value.ToString("0.0000", CultureInfo.InvariantCulture) };
            lastAnswers.Clear();
            foreach (var question in questions)
            {
                var turn = await desk.AskAsync(question, cancellationToken);
                var search = turn.ToolCalls.First(call => call.Name == "search_knowledge_base");
                cells.Add(RagToolResults.ParsePassages(search.Result).Count.ToString(CultureInfo.InvariantCulture));
                lastAnswers.Add(turn.Answer);
            }

            rows.Add(cells);
        }

        console.Table("floor", ["Floor", "Passages: pets question", "Passages: annual leave question"], rows);
        console.Line($"With a floor above every score the tool answers that nothing relevant was found and the agent declines: {lastAnswers[1]}");
        console.Line("The offline embeddings count words, so the unanswerable question scores like the answerable one and no floor separates them; with a real embedding model, calibrate the floor on your own queries (the retrieval lab prints the effect of a floor).");
        await desk.SetRelevanceFloorAsync(null, cancellationToken);
    }

    private static void CheckerStep(SampleConsole console)
    {
        console.Step("Check a forged answer");
        var returned = new[] { new ReturnedPassage("Office policy", "2", 1) };
        const string Forged = "Visitors register one working day ahead [Office policy, page 2]. Parking is free for everyone [Payroll guide, page 4]. Pets are welcome.";
        var check = CitationChecker.Check(Forged, returned);
        console.Line($"Answer: {Forged}");
        console.Line($"  citations: {Describe(check)}");
        foreach (var invalid in check.Invalid)
        {
            console.Line($"  invalid: {invalid} (no tool returned that document)");
        }

        foreach (var sentence in check.UncitedSentences)
        {
            console.Line($"  uncited: {sentence}");
        }
    }

    /// <summary>A short, stable description of a check.</summary>
    public static string Describe(CitationCheck check)
        => check.IsRefusal
            ? "none (the answer says it found nothing and cites nothing)"
            : $"{check.Citations.Count} found, {check.Invalid.Count} invalid, {check.UncitedSentences.Count} uncited sentences ({(check.Passed ? "passed" : "FAILED")})";

    /// <summary>One line that says what a tool call returned, without the passage text or any id.</summary>
    public static string Summarize(ScriptedToolCall call)
    {
        switch (call.Name)
        {
            case "search_knowledge_base":
            {
                var passages = RagToolResults.ParsePassages(call.Result);
                return passages.Count == 0
                    ? "no passages"
                    : $"{passages.Count} passages ({string.Join(", ", passages.Select(p => $"{p.Title} #{p.Chunk}" + (p.Page is null ? string.Empty : $" p.{p.Page}")))})";
            }

            case "search_document":
            {
                var matches = RagToolResults.ParseDocumentMatches(call.Result);
                return $"{matches.Count} matches (chunks {string.Join(", ", matches.Select(match => match.ChunkIndex?.ToString(CultureInfo.InvariantCulture) ?? "?"))})";
            }

            default:
                return "ok";
        }
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
