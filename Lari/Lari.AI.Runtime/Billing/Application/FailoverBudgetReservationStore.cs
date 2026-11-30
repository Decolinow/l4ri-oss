using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The outermost wrapper of the hold store: when the shared store does not answer, the hold is taken in a process-local store and counted
/// (<c>lari.budget.holds.fallback{to="local"}</c>), and the call goes on (a hold store that is down must not stop every model call).
/// A refusal for the budget (<see cref="LariException"/>) and the cancellation of the caller are not store failures and pass through.
/// A release goes to both stores, since an unknown id is harmless; a sum adds the local holds, which exist only while the shared store failed.
/// </summary>
public sealed class FailoverBudgetReservationStore : IBudgetReservationStore
{
    private readonly IBudgetReservationStore _primary;
    private readonly IBudgetReservationStore _local;
    private readonly ILogger? _logger;
    private long _lastWarningTicks;

    /// <summary>
    /// Creates the store: reservations go to <paramref name="primary"/> and to <paramref name="local"/> when the primary fails.
    /// </summary>
    public FailoverBudgetReservationStore(IBudgetReservationStore primary, IBudgetReservationStore local, ILogger<FailoverBudgetReservationStore>? logger = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _primary.TryHoldAsync(hold, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
        {
            Warn(exception, "hold");
            LariDiagnostics.RecordBudgetHoldFallback("local");
            return await _local.TryHoldAsync(hold, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
    {
        // Both stores: the hold may have been taken locally while the shared store was down, or in the shared store before it went down.
        await _local.ReleaseAsync(tenantId, holdId, cancellationToken).ConfigureAwait(false);
        try
        {
            await _primary.ReleaseAsync(tenantId, holdId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
        {
            // The hold lapses by itself at its expiry; a failed release is a stale hold, never a failed call.
            Warn(exception, "release");
        }
    }

    /// <inheritdoc />
    public async ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await _local.ExtendAsync(tenantId, holdId, expiresAt, cancellationToken).ConfigureAwait(false);
        try
        {
            await _primary.ExtendAsync(tenantId, holdId, expiresAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
        {
            Warn(exception, "extend");
        }
    }

    /// <inheritdoc />
    public async ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var local = await _local.SumLiveAsync(tenantId, userId, agentId, unit, currency, now, cancellationToken).ConfigureAwait(false);
        try
        {
            return local + await _primary.SumLiveAsync(tenantId, userId, agentId, unit, currency, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
        {
            Warn(exception, "sum");
            return local;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var local = await _local.ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false);
        try
        {
            var shared = await _primary.ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false);
            return local.Count == 0 ? shared : shared.Concat(local).ToList();
        }
        catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
        {
            Warn(exception, "list");
            return local;
        }
    }

    private static bool IsStoreFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not LariException
            && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private void Warn(Exception exception, string operation)
    {
        // One warning every 30 seconds at most: a store outage must not flood the log once per call.
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarningTicks);
        if (now - last < 30_000 && last != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lastWarningTicks, now);
        _logger?.LogWarning(
            exception,
            "The shared budget hold store did not answer ({Operation}); holds are kept in this process until it does. Replicas do not see each other's holds meanwhile.",
            operation);
    }
}
