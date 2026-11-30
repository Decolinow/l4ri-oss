namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The size of the next model call of an agent, computed from its definition alone: the system prompt, the tool schemas, a configured
/// typical history and user turn (a definition has no session, so these two are assumptions the screen labels as such) and the output cap.
/// A pure function of the definition and the options: it holds no state, so every replica and every restart gives the same figure.
/// </summary>
/// <param name="Tokens">The sum of the parts.</param>
/// <param name="Usd">
/// <see cref="Tokens"/> priced with the model's input prices for the input parts and its output price for the output cap;
/// <c>null</c> when the model has no price (never zero).
/// </param>
public sealed record PreflightEstimate(
    long Tokens,
    long SystemPromptTokens,
    long ToolSchemaTokens,
    long HistoryTokens,
    long UserTurnTokens,
    long OutputCapTokens,
    decimal? Usd,
    string? Currency);

/// <summary>
/// What the estimates of the agents in the scope of one budget say about it: the smallest and the largest next-call estimate, how many
/// agents are in scope and how many of them have an estimate larger than what the budget has left.
/// </summary>
public sealed record AgentEstimateSummary(
    long? SmallestTokens,
    long? LargestTokens,
    int AgentsInScope,
    int AgentsBlocked,
    decimal? SmallestUsd,
    long HeldTokens = 0,
    decimal HeldAmount = 0m)
{
    /// <summary>No agent in scope has an estimate.</summary>
    public static AgentEstimateSummary None { get; } = new(null, null, 0, 0, null);
}
