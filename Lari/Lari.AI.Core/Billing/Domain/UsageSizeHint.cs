namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The size of a model call in characters, for the call whose provider reported no token usage: the usage recorder turns it into an
/// estimate (<see cref="UsageEstimation.CharactersPerToken"/> characters per token) so the call still counts toward budgets. The row
/// it writes is flagged <see cref="EmbeddingUsageRecord.IsEstimated"/>.
/// </summary>
/// <param name="InputCharacters">The characters sent to the model (instructions, messages, prompt).</param>
/// <param name="OutputCharacters">The characters the model sent back (text, reasoning, tool call arguments).</param>
public readonly record struct UsageSizeHint(long InputCharacters, long OutputCharacters);

/// <summary>The one estimate of tokens from characters, used when the provider reports no usage.</summary>
public static class UsageEstimation
{
    /// <summary>About four characters per token, the same rule of thumb the runtime uses to size context.</summary>
    public const int CharactersPerToken = 4;

    /// <summary>The tokens of <paramref name="characters"/>, rounded up; zero for no text.</summary>
    public static int TokensFor(long characters)
        => characters <= 0 ? 0 : (int)Math.Min(int.MaxValue, (characters + CharactersPerToken - 1) / CharactersPerToken);
}
