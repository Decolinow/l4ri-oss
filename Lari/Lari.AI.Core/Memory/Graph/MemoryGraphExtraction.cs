namespace Lari.AI.Core.Memory.Graph;

/// <summary>How a quote was found in the memory text.</summary>
public enum GroundingKind
{
    /// <summary>An ordinal substring of the memory.</summary>
    Exact,

    /// <summary>Found after folding (case, accents, quotes, dashes, whitespace); the offsets point into the original text.</summary>
    Normalised
}

/// <summary>Whether a relation is stated or denied by the memory. Hypothetical and planned statements are never stored.</summary>
public enum RelationPolarity
{
    /// <summary>The memory states the relation.</summary>
    Affirmed,

    /// <summary>The memory denies the relation ("does not work at ...").</summary>
    Negated
}

/// <summary>A verbatim quote of the memory with the character offsets the code computed (never taken from the model).</summary>
/// <param name="Quote">The quoted text, as it appears in the memory.</param>
/// <param name="Start">Index of the first character of the quote in the memory text.</param>
/// <param name="End">Index after the last character of the quote (exclusive).</param>
/// <param name="Grounding">How the quote was located.</param>
public sealed record Evidence(string Quote, int Start, int End, GroundingKind Grounding);

/// <summary>One memory to extract a graph from. Tenant and user scope the result; the remaining fields are attribution only.</summary>
/// <param name="TenantId">The tenant that owns the memory.</param>
/// <param name="UserId">The user that owns the memory; first-person statements refer to this user.</param>
/// <param name="MemoryId">The memory id the graph is written under.</param>
/// <param name="Content">The memory text the quotes must be found in.</param>
/// <param name="Language">Language hint for the model, when known.</param>
/// <param name="AgentId">The agent that saved the memory, for usage attribution.</param>
/// <param name="SessionId">The session the memory was saved in, for usage attribution.</param>
/// <param name="RunId">The run that saved the memory, for usage attribution.</param>
public sealed record MemoryGraphExtractionRequest(
    string TenantId,
    string UserId,
    string MemoryId,
    string Content,
    string? Language = null,
    string? AgentId = null,
    string? SessionId = null,
    string? RunId = null);

/// <summary>An entity found in a memory, with the quote that proves it.</summary>
/// <param name="Id">Id of the entity within this extraction; relations refer to it.</param>
/// <param name="Name">The name as written in the memory.</param>
/// <param name="Type">An entity type of the <see cref="MemoryGraphVocabulary"/>.</param>
/// <param name="CanonicalKey">The folded key that merges the same entity across memories (case, accents and spacing removed).</param>
/// <param name="Aliases">Other surface forms of the entity found in the same memory.</param>
/// <param name="Evidence">The quote of the memory that names the entity.</param>
/// <param name="Confidence">Model confidence from 0 to 1; entities below the configured minimum are dropped before this point.</param>
public sealed record ExtractedEntity(
    string Id,
    string Name,
    string Type,
    string CanonicalKey,
    IReadOnlyList<string> Aliases,
    Evidence Evidence,
    double Confidence);

/// <summary>A typed relation between two entities of the same extraction, with the quote that proves it.</summary>
/// <param name="Id">Id of the relation within this extraction.</param>
/// <param name="SourceId">Id of the subject entity, or <see cref="MemoryGraphVocabulary.UserSubject"/> for the user.</param>
/// <param name="Type">A relation type of the vocabulary; its subject and object types are checked against it.</param>
/// <param name="TargetId">Id of the object entity.</param>
/// <param name="Evidence">The quote of the memory that states (or denies) the relation.</param>
/// <param name="Confidence">Model confidence from 0 to 1.</param>
/// <param name="Verified">True when the verification pass confirmed that the quote supports the relation.</param>
/// <param name="Polarity">Whether the memory states or denies the relation.</param>
public sealed record ExtractedRelation(
    string Id,
    string SourceId,
    string Type,
    string TargetId,
    Evidence Evidence,
    double Confidence,
    bool Verified,
    RelationPolarity Polarity = RelationPolarity.Affirmed);

/// <summary>Counters of one extraction: what the model proposed and why items were dropped. Nothing here contains memory text.</summary>
/// <param name="ModelEntities">Entities the model proposed, including those dropped for their type.</param>
/// <param name="ModelRelations">Relations the model proposed, including those dropped for their type.</param>
/// <param name="DroppedUngrounded">Items dropped because their quote could not be found in the memory.</param>
/// <param name="DroppedLowConfidence">Items dropped below the minimum confidence.</param>
/// <param name="DroppedType">Items dropped for a type outside the vocabulary, or an entity name that failed the quality filter.</param>
/// <param name="DroppedHypothetical">Relations dropped because the memory states them as hypothetical or planned.</param>
/// <param name="DroppedIncompatible">Relations dropped because the subject or object type does not fit the relation type.</param>
/// <param name="DroppedUnverified">Items dropped by the verification pass (or all relations, when verification was required and could not run).</param>
/// <param name="StoredNegated">Relations kept with negated polarity.</param>
/// <param name="Calls">Model calls made, the verification pass included.</param>
/// <param name="InputTokens">Input tokens of those calls, as the provider reported them.</param>
/// <param name="OutputTokens">Output tokens of those calls.</param>
public sealed record ExtractionStats(
    int ModelEntities = 0,
    int ModelRelations = 0,
    int DroppedUngrounded = 0,
    int DroppedLowConfidence = 0,
    int DroppedType = 0,
    int DroppedHypothetical = 0,
    int DroppedIncompatible = 0,
    int DroppedUnverified = 0,
    int StoredNegated = 0,
    int Calls = 0,
    int InputTokens = 0,
    int OutputTokens = 0);

/// <summary>The grounded result of extracting one memory: only entities and relations whose quote was located in the text.</summary>
public sealed record MemoryGraphExtraction(
    IReadOnlyList<ExtractedEntity> Entities,
    IReadOnlyList<ExtractedRelation> Relations,
    ExtractionStats Stats);

/// <summary>
/// Turns one memory into entities and relations, every one of them backed by a verbatim quote the code located in the text.
/// A failure to read the model answer throws <see cref="MemoryGraphExtractionException"/> with a machine code, never text of the memory.
/// </summary>
public interface IMemoryGraphExtractor
{
    /// <summary>The extractor version, for example <c>mg-ext/1.0.0+3f9a21bc</c>: the semantic version and a hash of the prompt, the schema, the vocabulary and the thresholds.</summary>
    string Version { get; }

    /// <summary>Extracts and grounds the entities and relations of one memory.</summary>
    /// <exception cref="MemoryGraphExtractionException">The model answer could not be used, or the call was blocked; the <see cref="MemoryGraphExtractionException.Code"/> says which.</exception>
    Task<MemoryGraphExtraction> ExtractAsync(MemoryGraphExtractionRequest request, CancellationToken cancellationToken);
}

/// <summary>The error codes of an extraction that could not finish. A code is final (not retried) or transient.</summary>
public static class MemoryGraphErrorCodes
{
    /// <summary>The model answer was not valid for the schema. Transient.</summary>
    public const string InvalidAnswer = "invalid_answer";
    /// <summary>The model provider failed. Transient.</summary>
    public const string ProviderError = "provider_error";
    /// <summary>The model call timed out. Transient.</summary>
    public const string Timeout = "timeout";
    /// <summary>A budget blocked the model call. Final.</summary>
    public const string Budget = "budget";
    /// <summary>Graph extraction is off for the tenant or agent. Final.</summary>
    public const string Disabled = "disabled";
    /// <summary>The graph store could not be reached. Transient.</summary>
    public const string StoreUnavailable = "store_unavailable";
    /// <summary>The memory no longer exists. Final.</summary>
    public const string MemoryGone = "memory_gone";
    /// <summary>The request was not valid (empty or oversized content). Final.</summary>
    public const string InvalidInput = "invalid_input";

    /// <summary>Whether a retry cannot help: the job is stored as failed instead of being rescheduled.</summary>
    public static bool IsFinal(string code) => code is Budget or Disabled or MemoryGone or InvalidInput;
}

/// <summary>An extraction that could not finish. The message never contains memory text.</summary>
public sealed class MemoryGraphExtractionException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>One of <see cref="MemoryGraphErrorCodes"/>.</summary>
    public string Code { get; } = code;
}
