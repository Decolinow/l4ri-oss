using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Conversations.Domain;

/// <summary>
/// A chat session: the conversation between a user and agents, with its accumulated usage.
/// </summary>
/// <param name="Id">Identifier of the session.</param>
/// <param name="TenantId">The tenant that owns the session.</param>
/// <param name="CreatedAt">When the session was created.</param>
/// <param name="UserId">The user who owns the session; <c>null</c> when none.</param>
public sealed record ChatSession(
    Guid Id,
    string TenantId,
    DateTimeOffset CreatedAt,
    string? UserId = null)
{
    /// <summary>When the owner pinned the session to the top of their list; <c>null</c> when it is not pinned.</summary>
    public DateTimeOffset? PinnedAt { get; init; }
    /// <summary>When the owner archived the session, which leaves it out of their list; <c>null</c> when it is not archived.</summary>
    public DateTimeOffset? ArchivedAt { get; init; }

    /// <summary>
    /// The session with the list state changed: <c>null</c> leaves a flag as it is. Archiving unpins and pinning unarchives, so a
    /// session is never both; a flag that is already set keeps its date.
    /// </summary>
    /// <param name="pinned">Pin or unpin.</param>
    /// <param name="archived">Archive or restore.</param>
    /// <param name="now">The date recorded for a flag that becomes set.</param>
    public ChatSession WithListState(bool? pinned, bool? archived, DateTimeOffset now)
    {
        var pinnedAt = pinned switch { true => PinnedAt ?? now, false => null, null => PinnedAt };
        var archivedAt = archived switch { true => ArchivedAt ?? now, false => null, null => ArchivedAt };
        if (archived == true) pinnedAt = null;
        else if (pinned == true) archivedAt = null;
        return this with { PinnedAt = pinnedAt, ArchivedAt = archivedAt };
    }

    /// <summary>
    /// The owner's rating of answers, keyed by the run id (<c>N</c> format), valued <c>up</c> or <c>down</c>. Change it only through <see cref="Ports.IChatSessionStore.SetAnswerFeedbackAsync"/>.
    /// </summary>
    public Dictionary<string, string> AnswerFeedback { get; init; } = new();

    /// <summary>The rating of the answer of <paramref name="runId"/>, or <c>null</c> when it has none.</summary>
    public string? FeedbackFor(Guid runId) => AnswerFeedback.GetValueOrDefault(runId.ToString("N"));

    /// <summary>The session with the answer of <paramref name="runId"/> rated, or with its rating removed for <c>null</c>.</summary>
    public ChatSession WithAnswerFeedback(Guid runId, string? rating)
    {
        var ratings = new Dictionary<string, string>(AnswerFeedback);
        if (rating is null) ratings.Remove(runId.ToString("N"));
        else ratings[runId.ToString("N")] = rating;
        return this with { AnswerFeedback = ratings };
    }

    /// <summary>Title of the session; <c>null</c> until one is set.</summary>
    public string? Title { get; init; }
    /// <summary>The agent the session uses by default; <c>null</c> for none.</summary>
    public AgentId? DefaultAgentId { get; init; }
    /// <summary>Free-form metadata. Empty by default.</summary>
    public Dictionary<string, string> Metadata { get; init; } = new();
    // CacheReadTokens/CacheWriteTokens default to 0
    // (not the TokenUsage constructor's own null default) so a freshly created
    // session never persists a BSON null in these fields — MongoDB's $inc
    // (IChatSessionStore.IncrementUsageAsync) errors if applied to a field whose
    // current value is null rather than a number or genuinely absent.
    /// <summary>Tokens used by the session so far.</summary>
    public TokenUsage TotalUsage { get; init; } = new(0, 0, 0, 0);
    /// <summary>Cost of the session so far, in <see cref="Currency"/>.</summary>
    public decimal TotalCost { get; init; } = 0;
    /// <summary>Currency of <see cref="TotalCost"/>. Defaults to USD.</summary>
    public string Currency { get; init; } = "USD";

    /// <summary>Per-model token usage + cost, keyed <c>providerName|modelId</c>.</summary>
    public Dictionary<string, ModelUsage> ModelUsage { get; init; } = new();

    /// <summary>Embedding tokens attributed to this conversation. Populated by
    /// embedding-aware session writers; the chat loop itself does not embed.</summary>
    public int EmbeddingTokens { get; init; } = 0;

    /// <summary>Cost of the embedding tokens attributed to the session, in <see cref="Currency"/>.</summary>
    public decimal EmbeddingCost { get; init; } = 0;

    /// <summary>
    /// The catalog skills read with <c>read_skill</c> that stay active for the rest of the conversation, in the order of first
    /// activation. A session stored before this member existed reads as an empty list. Change it only through
    /// <see cref="Ports.IChatSessionStore.ActivateSkillAsync"/> and <see cref="Ports.IChatSessionStore.RemoveActiveSkillsAsync"/>:
    /// a whole-session upsert can lose a concurrent activation.
    /// </summary>
    public List<SessionSkillActivation> ActiveSkills { get; init; } = new();
}

/// <summary>The values a rating of an answer takes.</summary>
public static class AnswerFeedback
{
    /// <summary>A good answer.</summary>
    public const string Up = "up";

    /// <summary>A bad answer.</summary>
    public const string Down = "down";
}
