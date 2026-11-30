using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Observability.Logging.Redaction;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.LgpdScan;

/// <summary>How a scan runs. Every member has an offline default.</summary>
public sealed record ScanOptions
{
    /// <summary>The folder to scan (every file in it, in ordinal name order).</summary>
    public required string DocumentsDirectory { get; init; }

    /// <summary>The LGPD mapping file.</summary>
    public required string MappingPath { get; init; }

    /// <summary>A JSON object <c>{ "sha256 of image": "text" }</c> for the offline OCR stand-in (null: no image text).</summary>
    public string? OcrFixturesPath { get; init; }

    /// <summary><c>true</c>: the model receives chunk text with every candidate replaced by a placeholder. <c>false</c> (inline): the raw text.</summary>
    public bool Masked { get; init; } = true;

    /// <summary>Stop after this many chunks have been sent to the agent (null: no limit).</summary>
    public int? MaxChunks { get; init; }

    /// <summary>Stop before a chunk when the cost so far reached this many US dollars.</summary>
    public decimal MaxCostUsd { get; init; } = 1.00m;

    /// <summary>Price of one million input tokens, in US dollars. The offline default is illustrative, not a quote.</summary>
    public decimal InputPricePerMillion { get; init; } = 0.15m;

    /// <summary>Price of one million output tokens, in US dollars. The offline default is illustrative, not a quote.</summary>
    public decimal OutputPricePerMillion { get; init; } = 0.60m;

    /// <summary>The chat client (null: the scripted auditor).</summary>
    public IChatClient? ChatClient { get; init; }

    /// <summary>The model id the agent carries (sent to a real chat client).</summary>
    public string ModelId { get; init; } = "scripted-model";

    /// <summary>An OCR service (null: the offline <see cref="FakeOcrService"/> loaded from <see cref="OcrFixturesPath"/>).</summary>
    public IOcrService? Ocr { get; init; }

    /// <summary>Whether the <c>tesseract</c> module is enabled for the tenant (OCR runs only when it is).</summary>
    public bool OcrEnabled { get; init; } = true;

    /// <summary>The detector (null: all categories).</summary>
    public PersonalDataDetector? Detector { get; init; }

    /// <summary>Keep run events, tool arguments and raw log lines in memory so a test can search them. Off in normal runs.</summary>
    public bool CaptureAudit { get; init; }

    /// <summary>Where scrubbed log lines go (null: nowhere).</summary>
    public TextWriter? LogWriter { get; init; }

    /// <summary>Chunk budget in tokens.</summary>
    public int MaxTokensPerChunk { get; init; } = 300;

    /// <summary>Overlap between chunks in tokens.</summary>
    public int OverlapTokens { get; init; } = 30;
}

/// <summary>What was captured when <see cref="ScanOptions.CaptureAudit"/> is on.</summary>
public sealed class ScanAudit
{
    /// <summary>Every run event as JSON.</summary>
    public List<string> Events { get; } = [];

    /// <summary>The arguments of every tool call as JSON.</summary>
    public List<string> ToolArguments { get; } = [];

    /// <summary>Every log message before redaction.</summary>
    public List<string> LogLines { get; } = [];

    /// <summary>The scripted client, whose requests show what the model received (null with a real client).</summary>
    public ScriptedChatClient? Chat { get; set; }
}

/// <summary>One file of the scan.</summary>
/// <param name="File">The file name.</param>
/// <param name="Format">The upper-case extension.</param>
/// <param name="Chunks">Chunks produced.</param>
/// <param name="Candidates">Distinct candidates the detector found (overlap repeats counted once).</param>
/// <param name="Note">A short note (OCR text added, OCR skipped, or the error code of a file that could not be read).</param>
public sealed record FileScan(string File, string Format, int Chunks, int Candidates, string Note);

/// <summary>The outcome of a scan.</summary>
public sealed class ScanResult
{
    /// <summary>Per-file summary in processing order.</summary>
    public required IReadOnlyList<FileScan> Files { get; init; }

    /// <summary>The chunks, with raw text (in process only).</summary>
    public required ChunkStore Store { get; init; }

    /// <summary>The findings the agent reported.</summary>
    public required FindingCollector Findings { get; init; }

    /// <summary>The mapping used.</summary>
    public required LgpdMapping Mapping { get; init; }

    /// <summary>Chunks sent to the agent.</summary>
    public int ChunksReviewed { get; init; }

    /// <summary>Chunks the agent was not asked about because the detector found nothing in them.</summary>
    public int ChunksWithoutCandidates { get; init; }

    /// <summary>Why the scan stopped early, or null.</summary>
    public string? StoppedReason { get; init; }

    /// <summary>Cost in US dollars from the reported token usage and the configured prices.</summary>
    public decimal CostUsd { get; init; }

    /// <summary>Whether the run was masked.</summary>
    public bool Masked { get; init; }

    /// <summary>The captured audit data (null unless requested).</summary>
    public ScanAudit? Audit { get; init; }
}

/// <summary>
/// The scan pipeline: extract each file (tenant-aware, OCR only when the module is enabled), chunk it, detect candidates, then start
/// one <c>lgpd-auditor</c> run per chunk that has candidates. Findings are read from the <see cref="FindingCollector"/>, never from
/// model text. Run history, chat messages and event sinks hold raw content, so this host registers no durable event history and no sink.
/// </summary>
public static class LgpdScanner
{
    /// <summary>The tenant the scan runs as.</summary>
    public const string Tenant = SampleHostDefaults.TenantId;

    /// <summary>Runs the scan.</summary>
    public static async Task<ScanResult> RunAsync(ScanOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mapping = LgpdMapping.Load(options.MappingPath);
        var detector = options.Detector ?? new PersonalDataDetector();
        var store = new ChunkStore(detector);
        var collector = new FindingCollector();
        var audit = options.CaptureAudit ? new ScanAudit() : null;

        var scripted = options.ChatClient is null ? new ScriptedChatClient().WhenRequest(new AuditorPolicy(mapping).Decide) : null;
        if (audit is not null)
        {
            audit.Chat = scripted;
        }

        var services = new ServiceCollection();
        services.AddSingleton<IOcrService>(options.Ocr ?? LoadFakeOcr(options.OcrFixturesPath));
        services.AddSingleton<ILoggerProvider>(new RedactingLogProvider(options.LogWriter, audit?.LogLines));
        services.AddLariSampleHost(new SampleOptions { ChatClient = options.ChatClient ?? scripted });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(Tenant, options.OcrEnabled ? new[] { "tesseract" } : Array.Empty<string>());
        var log = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Lari.Samples.LgpdScan");

        var files = new List<FileScan>();
        await ParseAndChunkAsync(provider, options, store, files, log, cancellationToken);

        var agent = await RegisterAgentAsync(provider, store, collector, mapping, options, cancellationToken);
        var reviewed = 0;
        var withoutCandidates = 0;
        decimal cost = 0;
        string? stopped = null;
        var runtime = provider.GetRequiredService<IAgentRuntime>();
        foreach (var chunk in store.Chunks)
        {
            if (chunk.Candidates.Count == 0)
            {
                withoutCandidates++;
                continue;
            }

            if (options.MaxChunks is { } maxChunks && reviewed >= maxChunks)
            {
                stopped = $"Stopped after {reviewed} chunks (--max-chunks {maxChunks}); the report is partial.";
                break;
            }

            if (cost >= options.MaxCostUsd)
            {
                stopped = $"Stopped after {reviewed} chunks: the cost reached the limit of {options.MaxCostUsd.ToString("0.######", CultureInfo.InvariantCulture)} USD (--max-cost); the report is partial.";
                break;
            }

            var tokens = await ReviewAsync(runtime, agent, chunk, options.Masked, audit, cancellationToken);
            cost += (tokens.Input * options.InputPricePerMillion / 1_000_000m) + (tokens.Output * options.OutputPricePerMillion / 1_000_000m);
            reviewed++;
            // Counts and ids only: a log line never carries text of the document.
            log.LogInformation("Reviewed chunk {ChunkId} with {Candidates} candidates", chunk.Id, chunk.Candidates.Count);
        }

        return new ScanResult
        {
            Files = files,
            Store = store,
            Findings = collector,
            Mapping = mapping,
            ChunksReviewed = reviewed,
            ChunksWithoutCandidates = withoutCandidates,
            StoppedReason = stopped,
            CostUsd = cost,
            Masked = options.Masked,
            Audit = audit
        };
    }

    private static FakeOcrService LoadFakeOcr(string? path)
    {
        var ocr = new FakeOcrService();
        if (path is not null && File.Exists(path))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var property in document.RootElement.EnumerateObject())
            {
                ocr.RegisterHash(property.Name, property.Value.GetString() ?? string.Empty);
            }
        }

        return ocr;
    }

    private static async Task ParseAndChunkAsync(
        IServiceProvider provider, ScanOptions options, ChunkStore store, List<FileScan> files, ILogger log, CancellationToken cancellationToken)
    {
        var extractor = provider.GetRequiredService<IDocumentContentExtractor>();
        var chunker = provider.GetRequiredService<IChunkerFactory>()
            .Create(new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.MarkdownAware,
                MaxTokensPerChunk = options.MaxTokensPerChunk,
                OverlapTokens = options.OverlapTokens
            }, Tenant);

        foreach (var path in Directory.EnumerateFiles(options.DocumentsDirectory)
                     .Where(file => !Path.GetFileName(file).StartsWith('.'))
                     .OrderBy(file => Path.GetFileName(file), StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            var format = Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
            AI.Core.Documents.Domain.DocumentContent content;
            try
            {
                await using var stream = File.OpenRead(path);
                content = await extractor.ExtractAsync(Tenant, stream, name, null, cancellationToken);
            }
            catch (InvalidDataException)
            {
                files.Add(new FileScan(name, format, 0, 0, "failed: document_malformed"));
                log.LogWarning("File {File} could not be read: {Code}", name, "document_malformed");
                continue;
            }
            catch (NotSupportedException)
            {
                files.Add(new FileScan(name, format, 0, 0, "failed: unsupported_format"));
                log.LogWarning("File {File} could not be read: {Code}", name, "unsupported_format");
                continue;
            }

            var text = content.Text;
            var spans = content.PageSpans;
            var chunks = (await chunker.ChunkAsync(text, options.MaxTokensPerChunk, options.OverlapTokens, cancellationToken))
                .Where(chunk => !string.IsNullOrWhiteSpace(chunk.Content))
                .ToList();
            var before = store.Chunks.Count;
            for (var index = 0; index < chunks.Count; index++)
            {
                var location = RagChunkLocation.FromMetadata(chunks[index].Metadata);
                var page = PageLabel(spans, location);
                store.Add(name, index, chunks[index].Content, page);
            }

            var added = store.Chunks.Skip(before).ToList();
            var candidates = added.SelectMany(chunk => chunk.Candidates).Select(entry => (entry.Candidate.Category, entry.Ordinal)).Distinct().Count();
            var note = content.Text.Contains("--- OCR Extracted Text ---", StringComparison.Ordinal)
                ? "OCR text added"
                : content.Metadata is not null && content.Metadata.TryGetValue("ocr", out var ocr) ? $"OCR {ocr}" : string.Empty;
            files.Add(new FileScan(name, format, added.Count, candidates, note));
            log.LogInformation("Parsed file {File} into {Chunks} chunks", name, added.Count);
        }
    }

    private static string? PageLabel(IReadOnlyList<AI.Core.Documents.Domain.SourceSpan>? spans, RagChunkLocation location)
    {
        if (spans is null || location.CharStart is null)
        {
            return null;
        }

        var first = RagChunkLocation.PageAt(spans, location.CharStart.Value);
        var last = RagChunkLocation.PageAt(spans, Math.Max(location.CharStart.Value, (location.CharEnd ?? location.CharStart.Value) - 1)) ?? first;
        return new RagChunkLocation(first, last, null, null).PageLabel;
    }

    private static async Task<AgentDefinition> RegisterAgentAsync(
        IServiceProvider provider, ChunkStore store, FindingCollector collector, LgpdMapping mapping, ScanOptions options, CancellationToken cancellationToken)
    {
        var registry = provider.GetRequiredService<InMemoryToolRegistry>();
        await registry.RegisterAsync(new LgpdTools(store, collector, mapping), cancellationToken: cancellationToken);
        var tools = (await registry.ListAsync(ToolQuery.All, cancellationToken))
            .Where(tool => tool.Name is "detect_personal_data" or "report_finding")
            .ToList();
        var references = string.Join(
            "; ", mapping.Classes.Select(pair => $"{pair.Key} -> {pair.Value.Reference}, {pair.Value.Severity}"));
        var agent = AgentDefinitions.CreateDefault(
            name: "lgpd-auditor",
            description: "Judges candidates of personal data found in document chunks.",
            systemPrompt:
                "You screen document chunks for personal data under the Brazilian LGPD. For each chunk you are given: call detect_personal_data with the chunk id, "
                + "judge every candidate from its category, tier and masked excerpt, and call report_finding for each candidate that is personal data of a person. "
                + "Ignore text that only explains a format, a role mailbox in a code comment and health words in general information. "
                + "Never repeat a value of the document in a rationale. Use the reference and severity of this indicative mapping: " + references + ". "
                + "This is a screening aid, not legal advice.",
            tools: tools,
            chatClientName: SampleHostDefaults.ChatClientName,
            modelId: options.ModelId,
            tenantId: Tenant);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);
        return agent;
    }

    private static async Task<(long Input, long Output)> ReviewAsync(
        IAgentRuntime runtime, AgentDefinition agent, ChunkEntry chunk, bool masked, ScanAudit? audit, CancellationToken cancellationToken)
    {
        var text = masked ? ChunkStore.MaskedText(chunk) : chunk.Text;
        var prompt = $"Review chunk {chunk.Id} of file {chunk.File} (chunk index {chunk.Index}).\n"
            + (masked
                ? "Mode: masked. Every value found by the detector is replaced by a placeholder such as [CPF].\n"
                : "Mode: inline. The text is shown as it is.\n")
            + "Text:\n" + text;
        long input = 0;
        long output = 0;
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, prompt) { TenantId = Tenant, UserId = "scanner" }, cancellationToken))
        {
            if (audit is not null)
            {
                audit.Events.Add(JsonSerializer.Serialize(new { Type = evt.Type.ToString(), evt.Message, evt.Data }));
            }

            switch (evt.Type)
            {
                case AgentRunEventType.ToolCallStarted when audit is not null:
                    audit.ToolArguments.Add(JsonSerializer.Serialize(evt.Data));
                    break;
                case AgentRunEventType.UsageRecorded:
                {
                    var data = JsonSerializer.SerializeToElement(evt.Data);
                    if (data.TryGetProperty("Tokens", out var tokens))
                    {
                        input += tokens.GetProperty("InputTokens").GetInt64();
                        output += tokens.GetProperty("OutputTokens").GetInt64();
                    }

                    break;
                }
            }
        }

        return (input, output);
    }
}

/// <summary>
/// Passes every log message through the library's <see cref="LogRedactor"/> (the second line of defence; the first is not logging
/// text of documents) before it is written, and optionally keeps the raw message in memory so a test can prove none held a value.
/// </summary>
public sealed class RedactingLogProvider : ILoggerProvider
{
    private readonly TextWriter? _sink;
    private readonly List<string>? _raw;
    private readonly LogRedactor _redactor = new();

    /// <summary>Creates a provider; either argument may be null.</summary>
    public RedactingLogProvider(TextWriter? sink, List<string>? rawCapture)
    {
        _sink = sink;
        _raw = rawCapture;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class Logger(RedactingLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception) + (exception is null ? string.Empty : " " + exception.GetType().Name);
            if (owner._raw is not null)
            {
                lock (owner._raw)
                {
                    owner._raw.Add($"{category}: {message}");
                }
            }

            if (owner._sink is not null)
            {
                lock (owner._sink)
                {
                    owner._sink.WriteLine($"{logLevel}: {category}: {owner._redactor.Scrub(message)}");
                }
            }
        }
    }
}
