using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Compaction algorithm a <see cref="RuntimeContextBudget"/> should use. See
/// <c>IContextCompactor</c> implementations in
/// <c>Lari.AI.Runtime.Runs.Application</c>.
/// </summary>
public enum CompactionStrategy
{
    /// <summary>
    /// Deterministic, no-model-call truncation
    /// (<c>ExtractiveContextCompactor</c>). The default: zero extra cost and
    /// latency.
    /// </summary>
    Extractive,

    /// <summary>
    /// Asks a configured chat client to summarize the messages that would
    /// otherwise be dropped (<c>SummarizingContextCompactor</c>). Falls back
    /// to <see cref="Extractive"/> if the model call fails or times out.
    /// </summary>
    Summarized
}

/// <summary>
/// <c>AgentRunEvent.Data</c> payload for <c>AgentRunEventType.ContextCompacted</c>.
/// </summary>
public sealed record ContextCompactionRecorded(
    int TokensBefore,
    int TokensAfter,
    int DroppedMessageCount,
    CompactionStrategy Strategy,
    bool Reactive);

/// <summary>
/// Context-window guardrails used before every model request. The runtime
/// uses a conservative character-to-token estimate because providers do not
/// expose a common tokenizer contract through IChatClient.
/// </summary>
public sealed record RuntimeContextOptions
{
    /// <summary>Context window assumed for the model, in tokens, input and reserved output together (default 12000). Resolve raises values below 256 to 256.</summary>
    public int MaxInputTokens { get; init; } = 12_000;
    /// <summary>Tokens kept free for the answer (default 2000). Resolve clamps it to 128 through the window minus 128, and the runtime also caps the requested output tokens to it.</summary>
    public int ReservedOutputTokens { get; init; } = 2_000;
    /// <summary>Share of the input budget the loaded chat history may use (default 6000, at least 128 after Resolve).</summary>
    public int MaxHistoryTokens { get; init; } = 6_000;
    /// <summary>Most chat history messages loaded into a run (default 50, at least 1 after Resolve).</summary>
    public int MaxHistoryMessages { get; init; } = 50;
    /// <summary>Size limit of the compaction summary that replaces dropped messages (default 600, at least 64 after Resolve).</summary>
    public int MaxSummaryTokens { get; init; } = 600;
    /// <summary>Largest tool result, in characters, kept inline in the transcript (default 16000, at least 256 after Resolve); a longer result is stored by reference.</summary>
    public int MaxToolResponseCharacters { get; init; } = 16_000;
    /// <summary>Whether the model is shown every tool or only those the caller may use (default Always).</summary>
    public ToolExposureMode ToolExposureMode { get; init; } = ToolExposureMode.Always;
    /// <summary>Characters per token for the heuristic token counter when the model has no profile value (default 4). Resolve clamps it to 1.5 through 8.</summary>
    public double DefaultCharactersPerToken { get; init; } = 4d;

    /// <summary>
    /// Fraction of <see cref="RuntimeContextBudget.InputTokenBudget"/> at
    /// which compaction runs proactively, before the hard cap is hit. This
    /// leaves headroom for provider-side overhead the token counter cannot
    /// see (tool schemas, provider formatting).
    /// </summary>
    public double CompactionTriggerRatio { get; init; } = 0.85d;

    /// <summary>
    /// Fraction of the input budget a proactive compaction pass shrinks the transcript to. It is lower than
    /// <see cref="CompactionTriggerRatio"/> on purpose (hysteresis): after a pass the next rounds append new messages
    /// without crossing the trigger again, so the request prefix changes once and not on every round.
    /// </summary>
    public double CompactionTargetRatio { get; init; } = 0.60d;

    /// <summary>Compaction algorithm (default Extractive).</summary>
    public CompactionStrategy Strategy { get; init; } = CompactionStrategy.Extractive;

    /// <summary>
    /// Chat client name (resolved via <c>IChatClientProvider</c>) used to
    /// produce compaction summaries when <see cref="Strategy"/> is
    /// <see cref="CompactionStrategy.Summarized"/>. Required for that
    /// strategy to take effect; without it the runtime falls back to
    /// <see cref="CompactionStrategy.Extractive"/>.
    /// </summary>
    public string? SummarizationChatClientName { get; init; }

    /// <summary>Per-model overrides. A key is provider/model, the model id or the provider name, tried in that order and matched ignoring case.</summary>
    public IReadOnlyDictionary<string, RuntimeModelContextOptions> ModelProfiles { get; init; }
        = new Dictionary<string, RuntimeModelContextOptions>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Builds the effective budget for a chat client: the matching profile wins over these defaults, then every value is clamped to a safe range. When the target ratio is not below the trigger ratio it is set to 70 percent of the trigger. InputTokenBudget is the window minus the reserved output.</summary>
    public RuntimeContextBudget Resolve(ChatClientMetadata? metadata)
    {
        var profile = FindProfile(metadata);
        var maxInputTokens = Math.Max(256, profile?.MaxInputTokens ?? MaxInputTokens);
        var reservedOutputTokens = Math.Clamp(
            profile?.ReservedOutputTokens ?? ReservedOutputTokens,
            128,
            Math.Max(128, maxInputTokens - 128));
        var charactersPerToken = profile?.CharactersPerToken is > 0
            ? profile.CharactersPerToken.Value
            : Math.Clamp(DefaultCharactersPerToken, 1.5d, 8d);

        var triggerRatio = Math.Clamp(profile?.CompactionTriggerRatio ?? CompactionTriggerRatio, 0.1d, 1d);
        var targetRatio = Math.Clamp(profile?.CompactionTargetRatio ?? CompactionTargetRatio, 0.1d, 1d);
        if (targetRatio >= triggerRatio)
        {
            // A model profile that lowers only the trigger must still leave room between the two.
            targetRatio = Math.Max(0.1d, triggerRatio * 0.7d);
        }

        return new RuntimeContextBudget(
            InputTokenBudget: Math.Max(128, maxInputTokens - reservedOutputTokens),
            ReservedOutputTokens: reservedOutputTokens,
            MaxHistoryTokens: Math.Max(128, profile?.MaxHistoryTokens ?? MaxHistoryTokens),
            MaxHistoryMessages: Math.Max(1, profile?.MaxHistoryMessages ?? MaxHistoryMessages),
            MaxSummaryTokens: Math.Max(64, profile?.MaxSummaryTokens ?? MaxSummaryTokens),
            MaxToolResponseCharacters: Math.Max(256, profile?.MaxToolResponseCharacters ?? MaxToolResponseCharacters),
            CharactersPerToken: charactersPerToken,
            CompactionTriggerRatio: triggerRatio,
            CompactionTargetRatio: targetRatio,
            Strategy: profile?.Strategy ?? Strategy,
            SummarizationChatClientName: profile?.SummarizationChatClientName ?? SummarizationChatClientName);
    }

    private RuntimeModelContextOptions? FindProfile(ChatClientMetadata? metadata)
    {
        if (metadata is null || ModelProfiles.Count == 0)
        {
            return null;
        }

        var keys = new[]
        {
            $"{metadata.ProviderName}/{metadata.DefaultModelId}",
            metadata.DefaultModelId,
            metadata.ProviderName
        };
        foreach (var key in keys.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (ModelProfiles.TryGetValue(key, out var profile))
            {
                return profile;
            }

            var match = ModelProfiles.FirstOrDefault(pair =>
                string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match.Key))
            {
                return match.Value;
            }
        }

        return null;
    }
}

/// <summary>
/// Context settings for one model or provider. Every null member keeps the value of <see cref="RuntimeContextOptions"/>; see
/// <see cref="RuntimeContextOptions.ModelProfiles"/> for how a profile is found.
/// </summary>
public sealed record RuntimeModelContextOptions
{
    /// <summary>Override of the context window for this model; null keeps the global value.</summary>
    public int? MaxInputTokens { get; init; }
    /// <summary>Override of the reserved output tokens; null keeps the global value.</summary>
    public int? ReservedOutputTokens { get; init; }
    /// <summary>Override of the history token limit; null keeps the global value.</summary>
    public int? MaxHistoryTokens { get; init; }
    /// <summary>Override of the history message limit; null keeps the global value.</summary>
    public int? MaxHistoryMessages { get; init; }
    /// <summary>Override of the summary size limit; null keeps the global value.</summary>
    public int? MaxSummaryTokens { get; init; }
    /// <summary>Override of the inline tool result limit; null keeps the global value.</summary>
    public int? MaxToolResponseCharacters { get; init; }
    /// <summary>Characters per token for this model; a value of zero or less, or null, falls back to the global default.</summary>
    public double? CharactersPerToken { get; init; }
    /// <summary>Override of the trigger ratio; clamped to 0.1 through 1 by Resolve.</summary>
    public double? CompactionTriggerRatio { get; init; }
    /// <summary>Override of the target ratio; clamped to 0.1 through 1 by Resolve.</summary>
    public double? CompactionTargetRatio { get; init; }
    /// <summary>Override of the compaction strategy.</summary>
    public CompactionStrategy? Strategy { get; init; }
    /// <summary>Override of the chat client used for summaries.</summary>
    public string? SummarizationChatClientName { get; init; }
}

/// <summary>
/// The effective, clamped limits for one model, produced by <see cref="RuntimeContextOptions.Resolve"/>.
/// </summary>
/// <param name="InputTokenBudget">Tokens available for the request: the window minus <paramref name="ReservedOutputTokens"/>, at least 128.</param>
/// <param name="ReservedOutputTokens">Tokens kept free for the answer; also the cap on the requested output tokens.</param>
/// <param name="MaxHistoryTokens">Token limit of the loaded chat history.</param>
/// <param name="MaxHistoryMessages">Message limit of the loaded chat history.</param>
/// <param name="MaxSummaryTokens">Size limit of a compaction summary.</param>
/// <param name="MaxToolResponseCharacters">Largest tool result kept inline, in characters.</param>
/// <param name="CharactersPerToken">Ratio used by the heuristic token counter.</param>
/// <param name="CompactionTriggerRatio">Share of the input budget at which compaction starts.</param>
/// <param name="CompactionTargetRatio">Share of the input budget a compaction pass shrinks to; below the trigger ratio.</param>
/// <param name="Strategy">The compaction algorithm.</param>
/// <param name="SummarizationChatClientName">Chat client that writes summaries for the Summarized strategy.</param>
public sealed record RuntimeContextBudget(
    int InputTokenBudget,
    int ReservedOutputTokens,
    int MaxHistoryTokens,
    int MaxHistoryMessages,
    int MaxSummaryTokens,
    int MaxToolResponseCharacters,
    double CharactersPerToken,
    double CompactionTriggerRatio = 0.85d,
    double CompactionTargetRatio = 0.60d,
    CompactionStrategy Strategy = CompactionStrategy.Extractive,
    string? SummarizationChatClientName = null)
{
    /// <summary>
    /// Builds the <see cref="ITokenCounter"/> calibrated for this budget's
    /// <see cref="CharactersPerToken"/> ratio. Today this is always the
    /// heuristic counter; once provider-specific counters are registered,
    /// callers resolve through them first and fall back to this one.
    /// </summary>
    public ITokenCounter CreateTokenCounter(string? providerName = null, string? modelId = null)
        => new HeuristicTokenCounter(CharactersPerToken, providerName, modelId);
}

/// <summary>
/// Result of <see cref="ContextBudgetManager.SelectForCompaction"/>: the
/// messages a compaction strategy must preserve as-is (<see cref="SystemMessages"/>,
/// <see cref="Kept"/>) and the ones it must replace with a summary
/// (<see cref="Dropped"/>).
/// </summary>
public sealed record ContextSelection(
    IReadOnlyList<ChatMessage> SystemMessages,
    IReadOnlyList<ChatMessage> Kept,
    IReadOnlyList<ChatMessage> Dropped);

/// <summary>
/// Extractive, deterministic context compaction. It preserves system
/// instructions and the newest messages, while retaining short excerpts of
/// older messages as a bounded system summary. No extra model call is made.
/// </summary>
public static class ContextBudgetManager
{
    /// <summary>
    /// Marks a compaction summary message so <see cref="AssembleAndEnforceBudget"/>
    /// can find and preferentially shrink it (over the system prompt) if the
    /// assembled result still exceeds budget. Any summary text — extractive
    /// or model-generated — must start with this marker to get that
    /// treatment; see <see cref="FormatCompactionSummary"/>.
    /// </summary>
    public const string SummaryMarker = "Earlier context was compacted.";

    /// <summary>
    /// Marks the separately injected durable-memory block. It is a lower
    /// priority context aid than the agent's base system instructions and is
    /// therefore trimmed before those instructions when the assembled context
    /// is still too large.
    /// </summary>
    public const string MemoryContextMarker = "<DURABLE_MEMORY_CONTEXT>";

    /// <summary>
    /// Shrinks the messages to fit <paramref name="maxTokens"/>, keeping a summary of at most <paramref name="maxSummaryTokens"/> tokens for what is dropped.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Compact(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        double charactersPerToken,
        int maxSummaryTokens)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var budget = Math.Max(128, maxTokens);
        var ratio = Math.Clamp(charactersPerToken, 1.5d, 8d);
        if (EstimateTokens(messages, ratio) <= budget)
        {
            return messages.ToArray();
        }

        var selection = SelectForCompaction(messages, budget, ratio);
        var summary = selection.Dropped.Count > 0
            ? BuildSummary(selection.Dropped, ratio, maxSummaryTokens)
            : null;

        return AssembleAndEnforceBudget(selection.SystemMessages, selection.Kept, summary, budget, ratio);
    }

    /// <summary>
    /// Splits <paramref name="messages"/> into the system messages (always
    /// preserved), the newest conversational messages that fit
    /// <paramref name="maxTokens"/> ("kept"), and the older ones that don't
    /// ("dropped"). Shared by the extractive path and by
    /// <c>SummarizingContextCompactor</c>, which replaces the dropped
    /// messages with a model-generated summary instead of
    /// <see cref="BuildSummary"/>'s excerpt list.
    /// </summary>
    public static ContextSelection SelectForCompaction(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        double charactersPerToken)
    {
        var budget = Math.Max(128, maxTokens);
        var ratio = Math.Clamp(charactersPerToken, 1.5d, 8d);

        // An earlier compaction summary is not an instruction to preserve: it is the oldest content, and it is folded
        // into the new summary, so a long run keeps one summary instead of one per pass.
        var systemMessages = messages
            .Where(message => message.Role == ChatRole.System && !IsSummary(message))
            .ToList();
        var conversationalMessages = messages
            .Where(message => message.Role != ChatRole.System && !IsSummary(message))
            .ToList();
        var conversationUnits = BuildConversationUnits(conversationalMessages);
        var kept = new List<ChatMessage>();
        var dropped = new List<ChatMessage>();
        var remaining = budget - EstimateTokens(systemMessages, ratio);
        var pinUserMessage = false;

        for (var index = conversationUnits.Count - 1; index >= 0; index--)
        {
            var unit = conversationUnits[index];
            var estimate = EstimateTokens(unit, ratio);
            // Keep the newest conversational unit even when the system prompt
            // already consumes the nominal budget. The enforcement pass can
            // trim lower-priority context and the system prompt; dropping the
            // current user request would make the model answer without a
            // question at all. When that unit is a tool round, the user
            // message that started it is kept with it, so the enforcement
            // pass can shorten the round's results instead of dropping the round.
            if (estimate <= remaining
                || kept.Count == 0
                || (pinUserMessage && unit is [{ Role: var role }] && role == ChatRole.User))
            {
                // Keep an assistant tool-call message and its tool-result
                // message together. Truncating either side independently
                // produces an invalid provider conversation on the next turn.
                pinUserMessage = kept.Count == 0 && IsToolRound(unit);
                kept.InsertRange(0, unit);
                remaining -= estimate;
            }
            else
            {
                pinUserMessage = false;
                // A recalled-memory block that does not fit is discarded, not summarized: a summary is a system
                // message, and recalled memory is untrusted data that must never be promoted to that role.
                if (!(unit is [var only] && IsMemoryBlock(only)))
                {
                    dropped.InsertRange(0, unit);
                }
            }
        }

        dropped.InsertRange(0, messages.Where(IsSummary));

        return new ContextSelection(systemMessages, kept, dropped);
    }

    /// <summary>
    /// Concatenates system messages, an optional summary message, and the
    /// kept messages, then trims the result until it fits
    /// <paramref name="maxTokens"/>: oldest kept message first, then the
    /// summary (identified by <see cref="SummaryMarker"/>), then the system
    /// prompt itself as the last resort.
    /// </summary>
    public static IReadOnlyList<ChatMessage> AssembleAndEnforceBudget(
        IReadOnlyList<ChatMessage> systemMessages,
        IReadOnlyList<ChatMessage> kept,
        string? summary,
        int maxTokens,
        double charactersPerToken)
    {
        var budget = Math.Max(128, maxTokens);
        var ratio = Math.Clamp(charactersPerToken, 1.5d, 8d);

        var result = new List<ChatMessage>(systemMessages.Count + kept.Count + 1);
        result.AddRange(systemMessages);
        if (!string.IsNullOrEmpty(summary))
        {
            // A user message, not a system one: the summary is derived from untrusted history and must not change the
            // system text, which is part of the cached request prefix.
            result.Add(new ChatMessage(ChatRole.User, summary)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.CompactionSummary }
            });
        }

        result.AddRange(kept);
        while (result.Count > 0 && EstimateTokens(result, ratio) > budget)
        {
            // Remove the oldest conversational unit first. A tool result is
            // meaningful only with its preceding assistant function call, so
            // never leave one half of that pair in the prompt.
            var conversational = result
                .Select((message, index) => (message, index))
                .Where(item => item.message.Role != ChatRole.System && !IsMemoryBlock(item.message) && !IsSummary(item.message))
                .ToList();

            // Never discard the only conversational message: it is normally
            // the user's current request. First shrink lower-priority
            // generated context, then truncate that request if necessary.
            // Without this guard an oversized latest prompt was removed as
            // the "oldest" conversational item, leaving the model with no
            // user request at all.
            if (conversational.Count == 1
                && (TryTrimMarkedMessage(result, budget, ratio)
                    || TryRemoveMemoryBlock(result)))
            {
                continue;
            }

            if (conversational.Count == 1)
            {
                var onlyMessage = conversational[0];
                var withoutMessage = result
                    .Where((_, index) => index != onlyMessage.index)
                    .ToArray();
                var remainingMessageTokens = budget - EstimateTokens(withoutMessage, ratio);
                if (remainingMessageTokens > 8 && MessageText(onlyMessage.message).Length > 0)
                {
                    var truncated = TruncateMessage(
                        onlyMessage.message,
                        remainingMessageTokens - 4,
                        ratio);

                    // Only content that cannot shrink (tool calls) may be left, in which case this pass changed
                    // nothing and the next rule must act, or the loop would never end.
                    if (EstimateTokens(truncated, ratio) < EstimateTokens(onlyMessage.message, ratio))
                    {
                        result[onlyMessage.index] = truncated;
                        continue;
                    }
                }

                // If the base system prompt itself is larger than the budget,
                // trim it before considering the only user request. This keeps
                // the latest request visible even for an accidentally oversized
                // prompt or a very small model profile.
                var latestSystemIndex = result.FindIndex(message => message.Role == ChatRole.System);
                if (latestSystemIndex >= 0)
                {
                    var withoutLatestSystem = result
                        .Where((_, index) => index != latestSystemIndex)
                        .ToArray();
                    var remainingLatestSystemTokens = budget - EstimateTokens(withoutLatestSystem, ratio);
                    if (remainingLatestSystemTokens <= 8)
                    {
                        result.RemoveAt(latestSystemIndex);
                    }
                    else
                    {
                        result[latestSystemIndex] = TruncateMessage(
                            result[latestSystemIndex],
                            remainingLatestSystemTokens - 4,
                            ratio);
                    }

                    continue;
                }
            }

            // What is left is the newest tool round (with the user message that started it): shorten the round's
            // results rather than remove it, which would leave the model with only the system messages. When the
            // results cannot shrink further, the rules below trim the system messages instead; the round is removed
            // only when there is nothing else to trim.
            var roundOnly = TryGetNewestRound(result, conversational.Select(item => item.index).ToList(), out var toolIndexes);
            if (roundOnly && TryTruncateRound(result, toolIndexes, budget, ratio))
            {
                continue;
            }

            if (conversational.Count > 0 && !(roundOnly && result.Any(message => message.Role == ChatRole.System)))
            {
                var removable = conversational[0].index;
                var removeCount = 1;
                if (result[removable].Role == ChatRole.Assistant
                    && result[removable].Contents.Any(content => content is FunctionCallContent)
                    && removable + 1 < result.Count)
                {
                    // A single assistant tool round can contain several
                    // tool results. Remove the complete round together;
                    // leaving a later result without its function call makes
                    // the next provider request invalid.
                    while (removable + removeCount < result.Count
                        && result[removable + removeCount].Role == ChatRole.Tool)
                    {
                        removeCount++;
                    }
                }

                result.RemoveRange(removable, Math.Min(removeCount, result.Count - removable));
                continue;
            }

            var summaryIndex = result.FindIndex(IsSummary);
            if (summaryIndex >= 0)
            {
                var withoutSummary = result
                    .Where((_, index) => index != summaryIndex)
                    .ToArray();
                var remainingTokens = budget - EstimateTokens(withoutSummary, ratio);
                if (remainingTokens > 8)
                {
                    result[summaryIndex] = TruncateMessage(
                        result[summaryIndex],
                        remainingTokens - 4,
                        ratio);
                }
                else
                {
                    result.RemoveAt(summaryIndex);
                }

                continue;
            }

            if (TryRemoveMemoryBlock(result))
            {
                continue;
            }

            // A system prompt can itself exceed the available context. Keep
            // the prompt role, but trim its text as the final safety valve.
            var systemIndex = result.FindIndex(message => message.Role == ChatRole.System);
            if (systemIndex < 0)
            {
                break;
            }

            var withoutSystem = result
                .Where((_, index) => index != systemIndex)
                .ToArray();
            var remainingSystemTokens = budget - EstimateTokens(withoutSystem, ratio);
            if (remainingSystemTokens <= 8)
            {
                result.RemoveAt(systemIndex);
            }
            else
            {
                result[systemIndex] = TruncateMessage(
                    result[systemIndex],
                    remainingSystemTokens - 4,
                    ratio);
            }
        }

        return result;
    }

    /// <summary>An assistant message with tool calls followed by its tool messages, and nothing else.</summary>
    private static bool IsToolRound(IReadOnlyList<ChatMessage> unit)
        => unit.Count > 1
            && unit[0].Role == ChatRole.Assistant
            && unit[0].Contents.Any(content => content is FunctionCallContent)
            && unit.Skip(1).All(message => message.Role == ChatRole.Tool);

    /// <summary>
    /// Whether the conversational messages are exactly one tool round, optionally preceded by the user message that
    /// started it. <paramref name="toolIndexes"/> receives the positions of the round's tool messages in <paramref name="result"/>.
    /// </summary>
    private static bool TryGetNewestRound(List<ChatMessage> result, List<int> conversationalIndexes, out List<int> toolIndexes)
    {
        toolIndexes = [];
        var position = 0;
        if (position < conversationalIndexes.Count && result[conversationalIndexes[position]].Role == ChatRole.User)
        {
            position++;
        }

        if (position >= conversationalIndexes.Count - 1
            || result[conversationalIndexes[position]].Role != ChatRole.Assistant
            || !result[conversationalIndexes[position]].Contents.Any(content => content is FunctionCallContent))
        {
            return false;
        }

        for (position++; position < conversationalIndexes.Count; position++)
        {
            if (result[conversationalIndexes[position]].Role != ChatRole.Tool)
            {
                return false;
            }

            toolIndexes.Add(conversationalIndexes[position]);
        }

        return true;
    }

    /// <summary>
    /// Shortens the tool messages of the newest round so that the whole fits <paramref name="budget"/>, sharing what is
    /// left after every other message between them. Returns whether any message became shorter; a round whose results
    /// cannot shrink further (or no room is left) returns false, so the caller moves to the next rule.
    /// </summary>
    private static bool TryTruncateRound(List<ChatMessage> result, List<int> toolIndexes, int budget, double charactersPerToken)
    {
        var others = result.Where((_, index) => !toolIndexes.Contains(index)).ToArray();
        var left = budget - EstimateTokens(others, charactersPerToken);
        if (left <= 8)
        {
            return false;
        }

        var share = left / toolIndexes.Count - 4;
        var shortened = false;
        foreach (var index in toolIndexes)
        {
            var message = result[index];
            var allowance = share - message.Contents.Count;
            if (allowance < 1)
            {
                continue;
            }

            var truncated = TruncateMessage(message, allowance, charactersPerToken);
            if (EstimateTokens(truncated, charactersPerToken) < EstimateTokens(message, charactersPerToken))
            {
                result[index] = truncated;
                shortened = true;
            }
        }

        return shortened;
    }

    private static bool IsMemoryBlock(ChatMessage message)
        => MessageText(message).StartsWith(MemoryContextMarker, StringComparison.Ordinal);

    // Recalled memory is removed whole: a cut block would lose its closing tags and half a record.
    private static bool TryRemoveMemoryBlock(List<ChatMessage> result)
    {
        var index = result.FindIndex(IsMemoryBlock);
        if (index < 0) return false;

        result.RemoveAt(index);
        return true;
    }

    private static bool TryTrimMarkedMessage(
        List<ChatMessage> result,
        int budget,
        double charactersPerToken)
    {
        var index = result.FindIndex(IsSummary);
        if (index < 0) return false;

        var withoutMessage = result
            .Where((_, candidateIndex) => candidateIndex != index)
            .ToArray();
        var remainingTokens = budget - EstimateTokens(withoutMessage, charactersPerToken);
        if (remainingTokens <= 8)
        {
            result.RemoveAt(index);
        }
        else
        {
            result[index] = TruncateMessage(
                result[index],
                remainingTokens - 4,
                charactersPerToken);
        }

        return true;
    }

    /// <summary>
    /// Estimates the tokens of the message: its text divided by <paramref name="charactersPerToken"/> plus 4, at least 1.
    /// </summary>
    public static int EstimateTokens(ChatMessage message, double charactersPerToken)
        => Math.Max(1, EstimateTextTokens(MessageText(message), charactersPerToken) + 4);

    /// <summary>Estimates the tokens of all the messages.</summary>
    public static int EstimateTokens(IEnumerable<ChatMessage> messages, double charactersPerToken)
        => messages.Sum(message => EstimateTokens(message, charactersPerToken));

    /// <summary>
    /// Estimates the part of a provider request that is not represented by
    /// <see cref="ChatMessage"/> instances: function names, descriptions and
    /// JSON schemas. Providers count these definitions against the same
    /// context window, so reserving this estimate prevents a large toolset
    /// from consuming the message budget unnoticed.
    /// </summary>
    public static int EstimateToolTokens(IEnumerable<AITool> tools, double charactersPerToken)
    {
        var ratio = Math.Clamp(charactersPerToken, 1.5d, 8d);
        return tools
            .OfType<AIFunction>()
            .Sum(function => EstimateTextTokens(
                $"{function.Name}\n{function.Description}\n{function.JsonSchema.GetRawText()}",
                ratio) + 12);
    }

    /// <summary>
    /// <see cref="EstimateToolTokens(IEnumerable{AITool}, double)"/> for tool descriptors: builds the schema the same way the tool adapter
    /// does (<c>InputSchemaJson</c>, or the one built from the parameters), so the pre-flight estimate of an agent equals the estimate over the
    /// functions the runtime offers for the same tools.
    /// </summary>
    public static int EstimateToolDescriptorTokens(IEnumerable<Lari.AI.Core.Tools.Domain.ToolDescriptor> tools, double charactersPerToken)
        => EstimateToolTokens(tools.Select(tool => (AITool)new Lari.AI.Runtime.Tools.Reflection.DescriptorAIFunction(tool)), charactersPerToken);

    /// <summary>
    /// Character-ratio estimate for a bare string, without the per-message
    /// overhead constant <see cref="EstimateTokens(ChatMessage, double)"/>
    /// adds. Shared by <see cref="HeuristicTokenCounter"/> so the token
    /// counter and the compactor never disagree on the underlying math.
    /// </summary>
    public static int EstimateTextTokens(string text, double charactersPerToken)
        => (int)Math.Ceiling(text.Length / Math.Clamp(charactersPerToken, 1.5d, 8d));

    /// <summary>Returns the text parts of the message joined by line breaks.</summary>
    public static string MessageText(ChatMessage message)
        => string.Join(
            "\n",
            message.Contents.Select(content => content switch
            {
                TextContent text => text.Text,
                FunctionCallContent call => $"{call.Name} {JsonSerializer.Serialize(call.Arguments)}",
                FunctionResultContent result => result.Result?.ToString() ?? string.Empty,
                _ => content.ToString() ?? string.Empty
             }));

    private static IReadOnlyList<IReadOnlyList<ChatMessage>> BuildConversationUnits(
        IReadOnlyList<ChatMessage> messages)
    {
        var units = new List<IReadOnlyList<ChatMessage>>();
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == ChatRole.Assistant
                && message.Contents.Any(content => content is FunctionCallContent)
                && index + 1 < messages.Count)
            {
                var end = index + 1;
                while (end < messages.Count && messages[end].Role == ChatRole.Tool)
                {
                    end++;
                }

                units.Add(messages.Skip(index).Take(end - index).ToArray());
                index = end - 1;
            }
            else
            {
                units.Add([message]);
            }
        }

        return units;
    }

    private static string BuildSummary(
        IReadOnlyList<ChatMessage> dropped,
        double charactersPerToken,
        int maxSummaryTokens)
    {
        // The last eight dropped messages, except that an earlier summary (always first among the dropped) is kept
        // when there is one, so what it preserved is not lost on the next pass.
        var window = dropped.Count > 0 && IsSummary(dropped[0])
            ? dropped.Take(1).Concat(dropped.Skip(1).TakeLast(7))
            : dropped.TakeLast(8);
        var body = "Preserve these excerpts:\n"
            + string.Join(
                "\n",
                window.Select(message => IsSummary(message)
                    ? Truncate(StripSummaryHeader(MessageText(message)), 320)
                    : $"- {message.Role}: {Truncate(MessageText(message), 320)}"));
        return FormatCompactionSummary(body, charactersPerToken, maxSummaryTokens);
    }

    /// <summary>The text of an earlier summary without its marker and excerpt header, so folding it in does not nest headers.</summary>
    private static string StripSummaryHeader(string summary)
    {
        var body = summary[SummaryMarker.Length..].TrimStart();
        const string ExcerptHeader = "Preserve these excerpts:";
        return body.StartsWith(ExcerptHeader, StringComparison.Ordinal)
            ? body[ExcerptHeader.Length..].TrimStart()
            : body;
    }

    /// <summary>
    /// Whether <paramref name="message"/> is a compaction summary: tagged with <see cref="ChatMessageKinds.CompactionSummary"/>,
    /// or (after a truncation that dropped the tag) starting with <see cref="SummaryMarker"/>, whatever its role.
    /// </summary>
    public static bool IsSummary(ChatMessage message)
        => (message.AdditionalProperties?.TryGetValue(ChatMessageKinds.MetadataKey, out var kind) == true
                && string.Equals(kind?.ToString(), ChatMessageKinds.CompactionSummary, StringComparison.Ordinal))
            || MessageText(message).StartsWith(SummaryMarker, StringComparison.Ordinal);

    /// <summary>
    /// Prefixes <paramref name="body"/> with <see cref="SummaryMarker"/> and
    /// bounds it to <paramref name="maxSummaryTokens"/>. Used by both the
    /// extractive excerpt list and a model-generated summary, so the two
    /// strategies size and tag their output identically.
    /// </summary>
    public static string FormatCompactionSummary(string body, double charactersPerToken, int maxSummaryTokens)
    {
        var maxCharacters = Math.Max(
            32,
            (int)(Math.Max(16, maxSummaryTokens) * Math.Clamp(charactersPerToken, 1.5d, 8d)));
        return Truncate($"{SummaryMarker} {body}", maxCharacters);
    }

    /// <summary>
    /// Shortens a message to about <paramref name="remainingTokens"/> without changing its shape. A text-only message
    /// becomes one truncated text. A message with other content keeps every item: text and tool results are
    /// truncated in proportion to their length, and everything else (tool calls, reasoning) is copied as it is, so a
    /// truncated tool message still answers its call and a truncated assistant message still holds its calls.
    /// </summary>
    private static ChatMessage TruncateMessage(ChatMessage message, int remainingTokens, double charactersPerToken)
    {
        var allowance = Math.Max(0, (int)(remainingTokens * charactersPerToken));
        if (message.Contents.All(content => content is TextContent))
        {
            return new ChatMessage(message.Role, Truncate(MessageText(message), allowance))
            {
                AdditionalProperties = message.AdditionalProperties
            };
        }

        static int LengthOf(AIContent content) => content switch
        {
            TextContent text => text.Text?.Length ?? 0,
            FunctionResultContent result => result.Result?.ToString()?.Length ?? 0,
            _ => 0
        };

        var shrinkable = message.Contents
            .Where(content => content is TextContent or FunctionResultContent)
            .ToList();
        var shrinkableLength = shrinkable.Sum(LengthOf);
        var fixedLength = message.Contents
            .Where(content => content is not (TextContent or FunctionResultContent))
            .Sum(content => MessageText(new ChatMessage(message.Role, [content])).Length);
        var available = Math.Max(0, allowance - fixedLength);

        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            var share = shrinkableLength == 0
                ? 0
                : (int)((long)available * LengthOf(content) / shrinkableLength);
            switch (content)
            {
                case TextContent text when LengthOf(text) > share:
                    contents.Add(new TextContent(Truncate(text.Text ?? string.Empty, share)));
                    break;
                case FunctionResultContent result when LengthOf(result) > share:
                    contents.Add(new FunctionResultContent(result.CallId, Truncate(result.Result?.ToString() ?? string.Empty, share)));
                    break;
                default:
                    contents.Add(content);
                    break;
            }
        }

        return new ChatMessage(message.Role, contents) { AdditionalProperties = message.AdditionalProperties };
    }

    private static string Truncate(string value, int maxCharacters)
    {
        if (value.Length <= maxCharacters)
        {
            return value;
        }

        const string suffix = "\n[context excerpt truncated]";
        if (maxCharacters <= suffix.Length)
        {
            return value[..Math.Max(0, maxCharacters)];
        }

        return value[..(maxCharacters - suffix.Length)] + suffix;
    }
}
