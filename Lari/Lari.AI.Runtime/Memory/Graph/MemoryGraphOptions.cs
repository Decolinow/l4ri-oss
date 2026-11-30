using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>How the extraction asks the provider for a structured answer.</summary>
public enum MemoryGraphResponseFormat
{
    /// <summary>JSON mode (the default): the schema is in the instructions and the provider is asked for JSON.</summary>
    Json,

    /// <summary>The provider is given the JSON Schema (structured output), for providers that support it.</summary>
    JsonSchema,

    /// <summary>Plain text: the schema is in the instructions only.</summary>
    Text
}

/// <summary>
/// The settings of the memory graph (<c>Memory:Graph:*</c>). Extraction is off by default: with <see cref="Enabled"/> false no hook
/// and no worker run, a memory write costs nothing extra, and only the memory map (derived from the audit store) is available.
/// </summary>
public sealed class MemoryGraphOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Memory:Graph";

    /// <summary>Whether the graph is extracted from saved memories. Default <c>false</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>How entities and relations are extracted.</summary>
    public ExtractionOptions Extraction { get; set; } = new();

    /// <summary>How extracted relations are checked by a second model pass.</summary>
    public VerificationOptions Verification { get; set; } = new();

    /// <summary>How the background worker runs the extraction jobs.</summary>
    public WorkerOptions Worker { get; set; } = new();


    /// <summary>How a memory search uses the graph.</summary>
    public RecallOptions Recall { get; set; } = new();

    /// <summary>How long failed jobs are kept.</summary>
    public RetentionOptions Retention { get; set; } = new();

    /// <summary>Settings of the extraction pass.</summary>
    public sealed class ExtractionOptions
    {
        /// <summary>The chat module used for extraction (a cheaper model); unset means the tenant's default chat provider.</summary>
        public string? ChatClient { get; set; }

        /// <summary>The model passed to the chat client (or to the tenant default provider); unset is the provider default model.</summary>
        public string? Model { get; set; }

        /// <summary>Lowest confidence, from 0 to 1, a relation may have to be kept. Default 0.6.</summary>
        public double MinConfidence { get; set; } = 0.6;

        /// <summary>Most entities taken from one memory, from 1 to 12. Default 12.</summary>
        public int MaxEntities { get; set; } = 12;

        /// <summary>Most relations taken from one memory, from 1 to 12. Default 12.</summary>
        public int MaxRelations { get; set; } = 12;

        /// <summary>
        /// How the provider is asked for a structured answer. Default <see cref="MemoryGraphResponseFormat.Json"/>.
        /// </summary>
        public MemoryGraphResponseFormat ResponseFormat { get; set; } = MemoryGraphResponseFormat.Json;

        /// <summary>Sampling temperature, sent only when set (some provider API versions refuse it); results are stabilised by caching and verification otherwise.</summary>
        public float? Temperature { get; set; }

        /// <summary>Extra entity and relation types (a configuration section); validated at start.</summary>
        public VocabularyOptions Vocabulary { get; set; } = new();
    }

    /// <summary>The extra entity and relation types a deployment adds to the built-in vocabulary.</summary>
    public sealed class VocabularyOptions
    {
        /// <summary>Names of the extra entity types. Empty by default.</summary>
        public List<string> EntityTypes { get; set; } = [];

        /// <summary>The extra relation types. Empty by default.</summary>
        public List<RelationTypeOptions> RelationTypes { get; set; } = [];

        /// <summary>
        /// Builds the vocabulary: the built-in types plus the configured ones. Throws <see cref="ArgumentException"/> when a type is not valid.
        /// </summary>
        public MemoryGraphVocabulary Build()
            => MemoryGraphVocabulary.Extend(
                EntityTypes,
                RelationTypes.Select(relation => new MemoryGraphRelationType(
                    relation.Id, relation.Subjects, relation.Objects, relation.Symmetric, relation.UserSubjectAllowed)).ToArray());
    }

    /// <summary>One extra relation type.</summary>
    public sealed class RelationTypeOptions
    {
        /// <summary>Identifier of the relation type. Required.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>Entity types allowed as the subject.</summary>
        public List<string> Subjects { get; set; } = [];

        /// <summary>Entity types allowed as the object.</summary>
        public List<string> Objects { get; set; } = [];

        /// <summary>Whether the relation reads the same in both directions. Default <c>false</c>.</summary>
        public bool Symmetric { get; set; }

        /// <summary>Whether the user may be the subject. Default <c>false</c>.</summary>
        public bool UserSubjectAllowed { get; set; }
    }

    /// <summary>Settings of the verification pass.</summary>
    public sealed class VerificationOptions
    {
        /// <summary>
        /// Which extracted items are verified. Default <see cref="MemoryGraphVerificationMode.Relations"/>.
        /// </summary>
        public MemoryGraphVerificationMode Mode { get; set; } = MemoryGraphVerificationMode.Relations;

        /// <summary>A cheaper chat module for the verification; unset means the extraction client.</summary>
        public string? ChatClient { get; set; }

        /// <summary>The model of the verification pass; unset is the provider default model (the extraction model when the extraction client is used).</summary>
        public string? Model { get; set; }

        /// <summary>When true a relation the pass could not check (error, invalid answer) is dropped; otherwise it is kept unverified.</summary>
        public bool RequireVerified { get; set; }
    }

    /// <summary>Settings of the background worker.</summary>
    public sealed class WorkerOptions
    {
        /// <summary>Most jobs run at once, from 1 to 16. Default 2.</summary>
        public int MaxConcurrency { get; set; } = 2;

        /// <summary>Most attempts per job, from 1 to 20. Default 5.</summary>
        public int MaxAttempts { get; set; } = 5;

        /// <summary>Seconds between polls for new jobs, from 1 to 3600. Default 10.</summary>
        public int PollSeconds { get; set; } = 10;

        /// <summary>The minutes to wait before each retry; the last value repeats.</summary>
        public int[] RetryDelayMinutes { get; set; } = [1, 5, 30, 120];

        /// <summary>
        /// Minutes a job stays claimed by a worker before another may take it; at least 1. Default 5.
        /// </summary>
        public int LeaseMinutes { get; set; } = 5;
    }

    /// <summary>Settings of the graph-assisted memory search.</summary>
    public sealed class RecallOptions
    {
        /// <summary>
        /// Whether a memory search also uses the entity graph: results linked to the entities the query names get a bounded boost and a
        /// few graph-found memories are added. Off by default; with it off a search is exactly what it is without the memory graph.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Largest boost, from 0 to 0.5, added to the score of a result linked to the entities of the query. Default 0.1.
        /// </summary>
        public double Boost { get; set; } = 0.1;

        /// <summary>Most memories the graph may add to a search, from 0 to 5. Default 2.</summary>
        public int MaxAdded { get; set; } = 2;
    }

    /// <summary>Settings of the retention of extraction jobs.</summary>
    public sealed class RetentionOptions
    {
        /// <summary>Failed and dead extraction jobs are kept this many days, then purged.</summary>
        public int FailedJobDays { get; set; } = 7;
    }

    /// <summary>Binds the <c>Memory:Graph</c> section of the configuration.</summary>
    public static MemoryGraphOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MemoryGraphOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key when a value is outside its range, so a bad setting stops the host at start.</summary>
    public MemoryGraphVocabulary Validate()
    {
        if (Extraction.MinConfidence is < 0 or > 1)
        {
            throw new InvalidOperationException("Memory:Graph:Extraction:MinConfidence must be between 0 and 1.");
        }

        if (Extraction.MaxEntities is < 1 or > 12 || Extraction.MaxRelations is < 1 or > 12)
        {
            throw new InvalidOperationException("Memory:Graph:Extraction:MaxEntities and MaxRelations must be between 1 and 12.");
        }

        if (Worker.MaxConcurrency is < 1 or > 16 || Worker.MaxAttempts is < 1 or > 20 || Worker.PollSeconds is < 1 or > 3600
            || Worker.RetryDelayMinutes.Length == 0 || Worker.RetryDelayMinutes.Any(minutes => minutes < 0) || Worker.LeaseMinutes < 1)
        {
            throw new InvalidOperationException("Memory:Graph:Worker has a value outside its range.");
        }

        if (Recall.Boost is < 0 or > 0.5 || Recall.MaxAdded is < 0 or > 5)
        {
            throw new InvalidOperationException("Memory:Graph:Recall: Boost must be between 0 and 0.5 and MaxAdded between 0 and 5.");
        }

        if (Retention.FailedJobDays is < 1 or > 365)
        {
            throw new InvalidOperationException("Memory:Graph:Retention:FailedJobDays must be between 1 and 365.");
        }

        try
        {
            return Extraction.Vocabulary.Build();
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("Memory:Graph:Extraction:Vocabulary is not valid: " + exception.Message, exception);
        }
    }
}
