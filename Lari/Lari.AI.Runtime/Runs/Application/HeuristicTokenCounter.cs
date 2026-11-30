using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Default <see cref="ITokenCounter"/>: a calibrated characters-per-token
/// estimate, used when no provider-specific tokenizer is registered.
/// Delegates to <see cref="ContextBudgetManager"/>'s estimator so this
/// counter and the context compactor always agree on the same math.
/// </summary>
public sealed class HeuristicTokenCounter(
    double charactersPerToken,
    string? providerName = null,
    string? modelId = null) : ITokenCounter
{
    private readonly double _charactersPerToken = Math.Clamp(charactersPerToken, 1.5d, 8d);

    /// <inheritdoc />
    public string? ProviderName { get; } = providerName;

    /// <inheritdoc />
    public string? ModelId { get; } = modelId;

    /// <inheritdoc />
    public int CountTokens(IReadOnlyList<ChatMessage> messages)
        => ContextBudgetManager.EstimateTokens(messages, _charactersPerToken);

    /// <inheritdoc />
    public int CountTokens(string text)
        => Math.Max(1, ContextBudgetManager.EstimateTextTokens(text, _charactersPerToken));
}
