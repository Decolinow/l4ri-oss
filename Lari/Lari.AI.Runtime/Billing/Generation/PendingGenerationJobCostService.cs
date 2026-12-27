using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// Prices the pending jobs of the job ledger with the price in force now (override first, then the catalog) and the quantity each
/// job asked for. The estimate is read-time only: it is not written to the usage ledger, so a closed job is costed once, from its real result.
/// </summary>
public sealed class PendingGenerationJobCostService(IGenerationJobLedger ledger, IMediaCostService costs) : IPendingGenerationJobCostService
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingGenerationJobCost>> ListAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var jobs = await ledger.ListPendingAsync(tenantId, submittedBefore, limit, cancellationToken).ConfigureAwait(false);
        var estimates = new List<PendingGenerationJobCost>(jobs.Count);
        foreach (var job in jobs)
        {
            estimates.Add(new PendingGenerationJobCost(job.WithoutProviderData(), await EstimateAsync(job, cancellationToken).ConfigureAwait(false)));
        }

        return estimates;
    }

    /// <summary>The estimated cost of one job, or why it cannot be priced.</summary>
    public async Task<MediaCostResult> EstimateAsync(GenerationJobRecord job, CancellationToken cancellationToken = default)
    {
        if (job.Quantity is not { } quantity || quantity <= 0m)
        {
            return MediaCostResult.Unpriced("The job did not record how much it asked for.");
        }

        var measure = job.Kind == "image"
            ? new MediaUsageMeasure(Images: (int)Math.Ceiling(quantity), InputImages: job.InputImages, Variant: job.Variant)
            : new MediaUsageMeasure(InputImages: job.InputImages, Seconds: quantity, Variant: job.Variant);
        try
        {
            return await costs.CostAsync(job.Kind, job.ProviderName, job.ModelId, measure, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return MediaCostResult.Unpriced($"The price of the job could not be read ({exception.GetType().Name}).");
        }
    }
}
