using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Default <see cref="IContextCompactor"/>: the deterministic, no-model-call
/// truncation implemented by <see cref="ContextBudgetManager.Compact"/>. It
/// keeps system instructions and the newest messages, replacing dropped
/// ones with a bounded, truncated excerpt list.
/// </summary>
public sealed class ExtractiveContextCompactor : IContextCompactor
{
    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        RuntimeContextBudget budget,
        ITokenCounter tokenCounter,
        CancellationToken cancellationToken)
        => CompactAsync(messages, maxTokens, budget, tokenCounter, tenantId: null, cancellationToken);

    /// <summary>
    /// The extractive strategy never calls a model, so the tenant does not change its output.
    /// </summary>
    public ValueTask<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        RuntimeContextBudget budget,
        ITokenCounter tokenCounter,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var compacted = ContextBudgetManager.Compact(
            messages,
            maxTokens,
            budget.CharactersPerToken,
            budget.MaxSummaryTokens);
        return ValueTask.FromResult<IReadOnlyList<ChatMessage>>(compacted);
    }
}
