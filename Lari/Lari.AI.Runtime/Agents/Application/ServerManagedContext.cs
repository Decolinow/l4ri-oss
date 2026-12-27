using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// The context of a run that the provider shortens itself (<see cref="CompactionStrategy.ServerCompaction"/> or
/// <see cref="CompactionStrategy.ClearToolUses"/>). The run keeps and resends the whole transcript, so signed reasoning stays
/// valid; what the provider no longer reads is left out of the size estimate that triggers the runtime's own compaction.
/// </summary>
internal sealed class ServerManagedContext
{
    // Conventions shared with the model clients (they do not reference the runtime, so these are plain strings):
    // the service a client answers when it can shorten the context of a model,
    internal const string ServiceKey = "lari.context.server_edits";
    // the ChatOptions properties that ask for it, holding the trigger in input tokens,
    internal const string CompactionOptionKey = "lari.context.server_compaction";
    internal const string ClearToolUsesOptionKey = "lari.context.clear_tool_uses";
    // and the content property holding the block that stands for the messages before it.
    internal const string CompactionBlockKey = "lari.context.compaction";

    // The provider defaults; a smaller window lowers them through the compaction trigger ratio.
    private const int DefaultCompactionTrigger = 150_000;
    private const int MinimumCompactionTrigger = 50_000;
    private const int DefaultClearingTrigger = 100_000;
    private const int KeptToolResults = 3;
    private const int ClearedResultTokens = 16;

    private ServerManagedContext(CompactionStrategy strategy, int triggerTokens)
    {
        Strategy = strategy;
        TriggerTokens = triggerTokens;
    }

    public CompactionStrategy Strategy { get; }

    public int TriggerTokens { get; }

    /// <summary>Null when the budget asks for no server strategy, or the client cannot apply one to the model.</summary>
    public static ServerManagedContext? For(RuntimeContextBudget budget, IChatClient client, string? modelId)
    {
        if (budget.Strategy is not (CompactionStrategy.ServerCompaction or CompactionStrategy.ClearToolUses)
            || client.GetService(typeof(Func<string?, bool>), ServiceKey) is not Func<string?, bool> supports
            || !supports(modelId))
        {
            return null;
        }

        var compaction = budget.Strategy == CompactionStrategy.ServerCompaction;
        if (compaction && budget.ServerCompactionTriggerTokens is { } configured)
        {
            return new ServerManagedContext(budget.Strategy, Math.Max(MinimumCompactionTrigger, configured));
        }

        var trigger = Math.Min(
            compaction ? DefaultCompactionTrigger : DefaultClearingTrigger,
            (int)(budget.InputTokenBudget * budget.CompactionTriggerRatio));
        return new ServerManagedContext(budget.Strategy, compaction ? Math.Max(MinimumCompactionTrigger, trigger) : Math.Max(1, trigger));
    }

    public void Apply(ChatOptions options)
        => (options.AdditionalProperties ??= new AdditionalPropertiesDictionary())[
            Strategy == CompactionStrategy.ServerCompaction ? CompactionOptionKey : ClearToolUsesOptionKey] = TriggerTokens;

    /// <summary>The tokens of the messages the provider will read: <paramref name="tokensOf"/> summed over them.</summary>
    public int Count(IReadOnlyList<ChatMessage> messages, Func<ChatMessage, int> tokensOf)
    {
        var start = 0;
        if (Strategy == CompactionStrategy.ServerCompaction)
        {
            for (var index = messages.Count - 1; index > 0 && start == 0; index--)
            {
                if (messages[index].Contents.Any(content => content.AdditionalProperties?.ContainsKey(CompactionBlockKey) == true))
                {
                    start = index;
                }
            }
        }

        var total = 0;
        for (var index = 0; index < messages.Count; index++)
        {
            if (index >= start || messages[index].Role == ChatRole.System)
            {
                total += tokensOf(messages[index]);
            }
        }

        if (Strategy != CompactionStrategy.ClearToolUses || total <= TriggerTokens)
        {
            return total;
        }

        var results = 0;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var count = messages[index].Contents.OfType<FunctionResultContent>().Count();
            if (count == 0)
            {
                continue;
            }

            if (results >= KeptToolResults)
            {
                total -= Math.Max(0, tokensOf(messages[index]) - count * ClearedResultTokens);
            }

            results += count;
        }

        return total;
    }

    /// <summary>A counter that counts a message list as <see cref="Count"/> does.</summary>
    public ITokenCounter Wrap(ITokenCounter inner) => new Counter(this, inner);

    private sealed class Counter(ServerManagedContext context, ITokenCounter inner) : ITokenCounter
    {
        public string? ProviderName => inner.ProviderName;

        public string? ModelId => inner.ModelId;

        public int CountTokens(IReadOnlyList<ChatMessage> messages) => context.Count(messages, message => inner.CountTokens([message]));

        public int CountTokens(string text) => inner.CountTokens(text);
    }
}
