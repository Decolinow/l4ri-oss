namespace Lari.AI.Core.Conversations.Ports;

/// <summary>
/// What a host module knows for certain about a person at the start of a turn, such as the state of their long jobs. The runtime gives
/// the text to the model with the turn, before the user message, and hides it from the history shown to the person, so a later answer
/// does not rest on what the model remembers. Read on every turn: return null when there is nothing to say.
/// </summary>
public interface ITurnFactsProvider
{
    /// <summary>The facts in a few lines, written by the server; null when there is none.</summary>
    ValueTask<string?> GetFactsAsync(string tenantId, string userId, CancellationToken cancellationToken);
}
