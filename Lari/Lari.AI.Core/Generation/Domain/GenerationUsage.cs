namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// Metered usage a provider reported for one generation call. Every member is optional: a provider fills in only
/// what its response actually carries and leaves the rest null, so a null never means zero.
/// </summary>
/// <param name="InputTokens">Tokens consumed by the input (prompt and reference images).</param>
/// <param name="OutputTokens">Tokens produced as output.</param>
/// <param name="TotalTokens">Total tokens, as reported by the provider.</param>
/// <param name="DurationSeconds">Media duration the provider reported, in seconds.</param>
/// <param name="Characters">Characters the provider billed for, for text-to-speech.</param>
/// <param name="ThinkingTokens">Reasoning tokens billed on top of <paramref name="OutputTokens"/>, when the provider reports them separately.</param>
public sealed record GenerationUsage(
    long? InputTokens = null,
    long? OutputTokens = null,
    long? TotalTokens = null,
    double? DurationSeconds = null,
    long? Characters = null,
    long? ThinkingTokens = null)
{
    /// <summary>True when no member is set.</summary>
    public bool IsEmpty
        => InputTokens is null && OutputTokens is null && TotalTokens is null
            && DurationSeconds is null && Characters is null && ThinkingTokens is null;
}
