using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// Keeps the graph honest: purges failed and dead jobs after the retention window, and removes graph data of memories that no longer
/// exist (a delete that could not reach the graph store, or a memory removed by retention). Registered only when
/// <c>Memory:Graph:Enabled</c> is true. A reconciliation is idempotent and safe on every instance.
/// </summary>
public sealed class MemoryGraphReconciliationService(
    IMemoryGraphJobStore jobs,
    IMemoryGraphStoreResolver stores,
    IMemoryService memories,
    MemoryGraphOptions options,
    ITenantStore? tenants = null,
    ILogger<MemoryGraphReconciliationService>? logger = null,
    TimeProvider? clock = null) : BackgroundService
{
    private const int PageSize = 200;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly MemoryGraphJobState[] Retained = [MemoryGraphJobState.Failed, MemoryGraphJobState.Dead];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PurgeJobsAsync(stoppingToken);
                if (tenants is not null)
                {
                    foreach (var tenant in await tenants.ListAsync(false, stoppingToken))
                    {
                        await ReconcileTenantAsync(tenant.Id, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "The memory graph reconciliation failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Removes the failed and dead jobs older than the retention window. Returns how many.</summary>
    public async Task<int> PurgeJobsAsync(CancellationToken cancellationToken)
    {
        var olderThan = _clock.GetUtcNow().AddDays(-Math.Max(1, options.Retention.FailedJobDays));
        return await jobs.PurgeAsync(Retained, olderThan, cancellationToken);
    }

    /// <summary>Deletes the graph data of every memory of the tenant that is no longer stored. Returns how many memories were removed.</summary>
    public async Task<int> ReconcileTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var handle = await stores.ResolveAsync(tenantId, cancellationToken);
        if (handle is null)
        {
            return 0;
        }

        var removed = 0;
        string? afterUser = null;
        while (true)
        {
            var users = await handle.Store.ListUserIdsAsync(tenantId, PageSize, afterUser, cancellationToken);
            if (users.Count == 0)
            {
                break;
            }

            foreach (var userId in users)
            {
                removed += await ReconcileUserAsync(handle, tenantId, userId, cancellationToken);
            }

            afterUser = users[^1];
        }

        return removed;
    }

    private async Task<int> ReconcileUserAsync(MemoryGraphStoreHandle handle, string tenantId, string userId, CancellationToken cancellationToken)
    {
        var removed = 0;
        string? after = null;
        while (true)
        {
            var ids = await handle.Store.ListMemoryIdsAsync(tenantId, userId, PageSize, after, cancellationToken);
            if (ids.Count == 0)
            {
                break;
            }

            foreach (var memoryId in ids)
            {
                if (await memories.GetAsync(tenantId, userId, memoryId, cancellationToken) is null)
                {
                    removed += await handle.Store.DeleteMemoryAsync(tenantId, userId, memoryId, cancellationToken);
                    await jobs.DeleteForMemoryAsync(tenantId, memoryId, cancellationToken);
                }
            }

            after = ids[^1];
        }

        return removed;
    }
}
