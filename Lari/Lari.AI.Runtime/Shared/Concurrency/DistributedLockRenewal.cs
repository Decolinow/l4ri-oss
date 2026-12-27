using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Runtime.Shared.Concurrency;

/// <summary>
/// Keeps a distributed lock alive while a long piece of work runs, so the lock
/// does not expire in the middle of it.
/// </summary>
public static class DistributedLockRenewal
{
    /// <summary>
    /// Runs <paramref name="work"/> while renewing <paramref name="handle"/> every third of its expiry.
    /// The token given to the work is cancelled when a renewal reports that the lock was lost
    /// (or when the renewal itself keeps failing for a whole expiry), because another node may
    /// then be running the same work.
    /// </summary>
    /// <returns><c>true</c> when the lock was still held at the end; <c>false</c> when it was lost.</returns>
    public static async Task<bool> RunWithRenewalAsync(
        IDistributedLockHandle handle,
        TimeProvider timeProvider,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(work);

        using var workCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewalStop = new CancellationTokenSource();
        var lost = 0;

        var renewal = RenewLoopAsync(handle, timeProvider, workCts, renewalStop.Token, () => Volatile.Write(ref lost, 1));
        try
        {
            await work(workCts.Token);
        }
        catch (OperationCanceledException) when (
            Volatile.Read(ref lost) == 1 && !cancellationToken.IsCancellationRequested)
        {
            // The renewal cancelled the work because the lock was lost.
        }
        finally
        {
            await renewalStop.CancelAsync();
            await renewal;
        }

        return Volatile.Read(ref lost) == 0;
    }

    private static async Task RenewLoopAsync(
        IDistributedLockHandle handle,
        TimeProvider timeProvider,
        CancellationTokenSource workCts,
        CancellationToken stop,
        Action markLost)
    {
        var period = handle.Expiry / 3;
        if (period <= TimeSpan.Zero)
        {
            period = TimeSpan.FromMilliseconds(1);
        }

        var lastRenewed = timeProvider.GetUtcNow();
        using var timer = new PeriodicTimer(period, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                bool renewed;
                try
                {
                    renewed = await handle.RenewAsync(stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // A transient failure is retried at the next tick, until the lock would have expired anyway.
                    renewed = timeProvider.GetUtcNow() - lastRenewed < handle.Expiry;
                    if (renewed)
                    {
                        continue;
                    }
                }

                if (!renewed)
                {
                    markLost();
                    await workCts.CancelAsync();
                    return;
                }

                lastRenewed = timeProvider.GetUtcNow();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }
}
