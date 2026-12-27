using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>A job that was sent to a provider and not closed, with what it is expected to cost.</summary>
/// <param name="Job">The pending job.</param>
/// <param name="Estimate">
/// The cost at the price in force now and the quantity the job asked for, or the reason it cannot be priced (for example the
/// request did not say how many seconds it wanted). An unknown price is never reported as zero.
/// </param>
public sealed record PendingGenerationJobCost(GenerationJobRecord Job, MediaCostResult Estimate);

/// <summary>Estimates the cost of the generation jobs that are still pending, so spend that nobody fetched yet stays visible.</summary>
public interface IPendingGenerationJobCostService
{
    /// <summary>The pending jobs of the tenant submitted before <paramref name="submittedBefore"/>, each with its estimated cost.</summary>
    Task<IReadOnlyList<PendingGenerationJobCost>> ListAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default);
}
