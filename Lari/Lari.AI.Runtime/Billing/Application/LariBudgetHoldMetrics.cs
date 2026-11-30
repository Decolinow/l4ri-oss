using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>Binds the signals of the hold layers to the <c>lari.budget.holds.*</c> metrics of the runtime meter.</summary>
public sealed class LariBudgetHoldMetrics : IBudgetHoldMetrics
{
    /// <inheritdoc />
    public void Fallback(string to) => LariDiagnostics.RecordBudgetHoldFallback(to);

    /// <inheritdoc />
    public void MirrorDropped(long count) => LariDiagnostics.BudgetHoldsMirrorDroppedCounter.Add(count);

    /// <inheritdoc />
    public void Reconciled(string kind, long count)
        => LariDiagnostics.BudgetHoldsReconciledCounter.Add(count, new KeyValuePair<string, object?>("kind", kind));
}
