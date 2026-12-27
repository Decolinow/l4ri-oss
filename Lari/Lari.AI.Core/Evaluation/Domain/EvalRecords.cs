namespace Lari.AI.Core.Evaluation.Domain;

/// <summary>How an eval job ended up, as stored.</summary>
public static class EvalRunStates
{
    /// <summary>The cases were still running when the host stopped.</summary>
    public const string Interrupted = "Interrupted";
}

/// <summary>
/// A finished or running eval job as kept in the store. The report is the full result of the run. <c>ResumedFromRunId</c> links a run that
/// repeats an earlier one; <c>Metadata</c> holds what the host recorded to compare runs later, for example <c>promptHash</c> and <c>model</c>.
/// </summary>
public sealed record EvalRunRecord(
    string Id,
    string TenantId,
    string StartedBy,
    string State,
    int Rounds,
    IReadOnlyList<string> CaseIds,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Error,
    string? Version,
    EvalReport? Report,
    string? ResumedFromRunId = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    EvalMatrixReport? Matrix = null);

/// <summary>The rating a person gave an answer.</summary>
public enum EvalRating
{
    /// <summary>The answer helped.</summary>
    Up,

    /// <summary>The answer did not help.</summary>
    Down,
}

/// <summary>The reasons a person may give for a negative rating.</summary>
public static class EvalFeedbackReasons
{
    /// <summary>The answer is about something else than the question.</summary>
    public const string WrongTopic = "wrong_topic";

    /// <summary>The answer is in another language than the question.</summary>
    public const string WrongLanguage = "wrong_language";

    /// <summary>The answer states things that are not true or not in the records.</summary>
    public const string MadeUp = "made_up";

    /// <summary>The answer names an internal agent, tool or identifier.</summary>
    public const string InternalNames = "internal_names";

    /// <summary>A specialist should have done the work and did not.</summary>
    public const string NotDelegated = "not_delegated";

    /// <summary>Another reason, explained in the comment.</summary>
    public const string Other = "other";

    /// <summary>Every accepted reason.</summary>
    public static IReadOnlyList<string> All { get; } = [WrongTopic, WrongLanguage, MadeUp, InternalNames, NotDelegated, Other];
}

/// <summary>One rating of one answer. A person has at most one per message.</summary>
public sealed record EvalFeedback(
    string Id,
    string TenantId,
    string UserId,
    string SessionId,
    string MessageId,
    string? RunId,
    EvalRating Rating,
    IReadOnlyList<string> Reasons,
    string? Comment,
    string? Agent,
    IReadOnlyList<string> DelegatedTo,
    string? Version,
    DateTimeOffset CreatedAt,
    string? CandidateId);

/// <summary>What a promoted case checks.</summary>
public static class EvalCandidateKinds
{
    /// <summary>The answer is in Portuguese.</summary>
    public const string LanguagePt = "language_pt";

    /// <summary>The answer is in English.</summary>
    public const string LanguageEn = "language_en";

    /// <summary>The request is delegated to a first-level agent.</summary>
    public const string Delegation = "delegation";

    /// <summary>The answer names no internal agent, tool or identifier.</summary>
    public const string NoInternalNames = "no_internal_names";

    /// <summary>A judge reads the answer against the rubric.</summary>
    public const string Rubric = "rubric";

    /// <summary>Every accepted kind.</summary>
    public static IReadOnlyList<string> All { get; } = [LanguagePt, LanguageEn, Delegation, NoInternalNames, Rubric];
}

/// <summary>A case an administrator promoted from a negative rating. It runs next to the fixed suite.</summary>
public sealed record EvalCandidate(
    string Id,
    string TenantId,
    string FeedbackId,
    string Input,
    string Kind,
    string? Rubric,
    bool Enabled,
    DateTimeOffset CreatedAt);
