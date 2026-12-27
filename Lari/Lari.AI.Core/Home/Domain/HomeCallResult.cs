namespace Lari.AI.Core.Home.Domain;

/// <summary>How a call to the home ended.</summary>
public enum HomeCallOutcome
{
    /// <summary>The home did it.</summary>
    Succeeded,
    /// <summary>The home answered with an error.</summary>
    Failed,
    /// <summary>The home did not answer. Nothing is queued for later.</summary>
    Unreachable,
    /// <summary>The home refused the token.</summary>
    TokenRejected
}

/// <summary>The result of a call to the home.</summary>
/// <param name="Outcome">How it ended.</param>
public sealed record HomeCallResult(HomeCallOutcome Outcome)
{
    /// <summary>A short explanation of a failure, without the token.</summary>
    public string? Detail { get; init; }

    /// <summary>The state of the entity after the call, when known.</summary>
    public string? StateAfter { get; init; }
}
