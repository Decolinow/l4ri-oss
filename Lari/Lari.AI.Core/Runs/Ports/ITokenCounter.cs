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
