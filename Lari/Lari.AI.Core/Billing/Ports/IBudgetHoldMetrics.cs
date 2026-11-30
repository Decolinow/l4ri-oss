namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The signals of the layers around the budget hold store (the Redis layer and its mirror), so a layer project need not reference the runtime that
/// owns the meter. The host binds it to the <c>lari.budget.holds.*</c> metrics; the default does nothing.
/// </summary>
public interface IBudgetHoldMetrics
{
    /// <summary>A hold or sum was served by a lower layer because the shared store did not answer. <paramref name="to"/> is <c>durable</c> or <c>local</c>.</summary>
    void Fallback(string to);

    /// <summary>Mirror entries dropped because the queue to the durable store was full.</summary>
    void MirrorDropped(long count);

    /// <summary>Differences the reconciler repaired, by <paramref name="kind"/> (<c>released_durable</c> or <c>mirrored</c>).</summary>
    void Reconciled(string kind, long count);

    /// <summary>Does nothing.</summary>
    public static IBudgetHoldMetrics None { get; } = new NoMetrics();

    private sealed class NoMetrics : IBudgetHoldMetrics
    {
        public void Fallback(string to)
        {
        }

        public void MirrorDropped(long count)
        {
        }

        public void Reconciled(string kind, long count)
        {
        }
    }
}
