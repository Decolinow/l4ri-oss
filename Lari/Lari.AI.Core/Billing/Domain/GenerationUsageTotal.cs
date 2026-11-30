namespace Lari.AI.Core.Billing.Domain;

/// <summary>Summed generation spend of one tenant for one user, agent and currency inside a time window.</summary>
public sealed record GenerationUsageTotal(string? UserId, string? AgentId, string Currency, decimal TotalCost);
