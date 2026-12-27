using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Counts tokens for a prompt against a specific provider/model's
/// tokenization rules. Implementations range from a calibrated
/// characters-per-token heuristic (the default, used when no provider
/// tokenizer is available) to a provider-specific exact tokenizer.
/// </summary>
public interface ITokenCounter
{
    /// <summary>
    /// Provider this counter is calibrated for, or <see langword="null"/> if
    /// it is a generic fallback. Used by the resolver that picks the most
    /// specific counter for a given <c>ChatClientMetadata</c>.
    /// </summary>
    string? ProviderName { get; }

    /// <summary>
    /// Model this counter is calibrated for, or <see langword="null"/> if it
    /// applies to every model from <see cref="ProviderName"/>.
    /// </summary>
    string? ModelId { get; }

    /// <summary>Counts the tokens of the messages.</summary>
    int CountTokens(IReadOnlyList<ChatMessage> messages);

    /// <summary>Counts the tokens of the text.</summary>
    int CountTokens(string text);
}

/// <summary>A counter that can ask the provider for the exact count.</summary>
public interface IAsyncTokenCounter : ITokenCounter
{
    /// <summary>
    /// Counts the tokens of the messages, asking the provider. The counter keeps what it learnt, so a later
    /// <see cref="ITokenCounter.CountTokens(IReadOnlyList{ChatMessage})"/> of the same messages, or of a longer list that starts
    /// with them, uses it. A provider that cannot answer gives the local estimate, never an error.
    /// </summary>
    ValueTask<int> CountTokensAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default);
}

/// <summary>
/// A chat client that can count tokens exactly returns this from <c>GetService</c>; the runtime then counts with it instead of the
/// characters-per-token estimate.
/// </summary>
public interface ITokenCounterSource
{
    /// <summary>A counter for the model; <paramref name="fallback"/> answers whatever the provider cannot.</summary>
    ITokenCounter CreateCounter(string? modelId, ITokenCounter fallback);
}
