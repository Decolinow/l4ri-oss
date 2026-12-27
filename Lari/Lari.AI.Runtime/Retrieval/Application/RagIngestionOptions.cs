using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Host settings of document ingestion recovery (<c>Rag:Ingestion:*</c>). Operator-owned and not secret.
/// </summary>
public sealed record RagIngestionOptions
{
    /// <summary>Default lease of an ingestion claim.</summary>
    public static readonly TimeSpan DefaultLease = TimeSpan.FromSeconds(120);

    /// <summary>
    /// <c>Rag:Ingestion:Recovery:Enabled</c> (default true): whether the recovery worker runs in this host. The claim
    /// held by an ingestion in progress is independent of it.
    /// </summary>
    public bool RecoveryEnabled { get; init; } = true;

    /// <summary>
    /// <c>Rag:Ingestion:LeaseSeconds</c> (default 120): how long a claim lasts without renewal. An ingestion renews it every
    /// third of the lease, so a crashed process is recovered after at most this long.
    /// </summary>
    public TimeSpan Lease { get; init; } = DefaultLease;

    /// <summary>
    /// <c>Rag:Ingestion:Background</c> (default false): when true, <c>AddDocumentAsync</c> stores the document
    /// <c>Processing</c> and returns it without indexing, and the recovery worker indexes it (an upload wakes the worker at
    /// once); the admin upload, text-document and import routes then answer <c>202 Accepted</c>. It takes effect only
    /// when <see cref="RecoveryEnabled"/> is true and the catalog supports claims; otherwise the add stays synchronous.
    /// </summary>
    public bool Background { get; init; }

    /// <summary>
    /// <c>Rag:EntityExtraction:FailDocumentOnError</c> (default false): when true, a failing entity extraction ends the
    /// document <c>Failed</c> (<c>entity_extraction_failed</c>). By default the document stays indexed and carries the warning
    /// <c>graph_incomplete</c>. Budget and configuration errors stop the ingestion in both modes.
    /// </summary>
    public bool FailDocumentOnEntityExtractionError { get; init; }

    /// <summary>Default of <see cref="MaxContentCharacters"/>.</summary>
    public const int DefaultMaxContentCharacters = 4_000_000;

    /// <summary>Default of <see cref="MaxChunksPerDocument"/>.</summary>
    public const int DefaultMaxChunksPerDocument = 5_000;

    /// <summary>
    /// <c>Rag:Ingestion:MaxContentCharacters</c> (default 4,000,000): the longest extracted text a document may have. A longer
    /// one is refused before anything is stored (<c>rag_document_too_large</c>). The text lives in the catalog record, and a
    /// MongoDB document holds at most 16 MiB.
    /// </summary>
    public int MaxContentCharacters { get; init; } = DefaultMaxContentCharacters;

    /// <summary>
    /// <c>Rag:Ingestion:MaxChunksPerDocument</c> (default 5,000): the most chunks one document may produce. A document that
    /// chunks into more ends <c>Failed</c> before any embedding is paid (<c>rag_document_too_large</c>).
    /// </summary>
    public int MaxChunksPerDocument { get; init; } = DefaultMaxChunksPerDocument;

    /// <summary>Whether adds are queued for the worker: <see cref="Background"/> with the worker enabled.</summary>
    public bool BackgroundEnabled => Background && RecoveryEnabled;

    /// <summary><c>Rag:Ingestion:PollSeconds</c> (default 15): pause between two recovery passes.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// <c>Rag:Ingestion:MaxAttempts</c> (default 3): worker attempts before a document that keeps failing ends
    /// <c>Failed</c>.
    /// </summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>
    /// <c>Rag:Ingestion:BackoffSeconds</c> (default <c>30,120,600</c>): wait before the next attempt, indexed by the number
    /// of attempts made; the last value repeats.
    /// </summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } =
        [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(600)];

    /// <summary>The wait after <paramref name="attempt"/> failed attempts (1-based).</summary>
    public TimeSpan BackoffFor(int attempt)
        => Backoff.Count == 0
            ? TimeSpan.Zero
            : Backoff[Math.Clamp(attempt - 1, 0, Backoff.Count - 1)];

    /// <summary>Binds the <c>Rag:Ingestion</c> section; invalid values fall back to the defaults.</summary>
    public static RagIngestionOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var defaults = new RagIngestionOptions();
        var backoff = ParseBackoff(configuration["Rag:Ingestion:BackoffSeconds"]) ?? defaults.Backoff;
        return new RagIngestionOptions
        {
            RecoveryEnabled = configuration.GetValue("Rag:Ingestion:Recovery:Enabled", defaults.RecoveryEnabled),
            Background = configuration.GetValue("Rag:Ingestion:Background", defaults.Background),
            Lease = PositiveSeconds(configuration, "Rag:Ingestion:LeaseSeconds", defaults.Lease),
            PollInterval = PositiveSeconds(configuration, "Rag:Ingestion:PollSeconds", defaults.PollInterval),
            MaxAttempts = Math.Max(1, configuration.GetValue("Rag:Ingestion:MaxAttempts", defaults.MaxAttempts)),
            Backoff = backoff,
            MaxContentCharacters = PositiveInt(configuration, "Rag:Ingestion:MaxContentCharacters", defaults.MaxContentCharacters),
            MaxChunksPerDocument = PositiveInt(configuration, "Rag:Ingestion:MaxChunksPerDocument", defaults.MaxChunksPerDocument),
            FailDocumentOnEntityExtractionError = configuration.GetValue(
                "Rag:EntityExtraction:FailDocumentOnError", defaults.FailDocumentOnEntityExtractionError)
        };
    }

    private static int PositiveInt(IConfiguration configuration, string key, int fallback)
    {
        var value = configuration.GetValue<int?>(key);
        return value is > 0 ? value.Value : fallback;
    }

    private static TimeSpan PositiveSeconds(IConfiguration configuration, string key, TimeSpan fallback)
    {
        var seconds = configuration.GetValue<int?>(key);
        return seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : fallback;
    }

    private static IReadOnlyList<TimeSpan>? ParseBackoff(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parsed = new List<TimeSpan>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var seconds) || seconds < 0)
            {
                return null;
            }

            parsed.Add(TimeSpan.FromSeconds(seconds));
        }

        return parsed.Count == 0 ? null : parsed;
    }
}
