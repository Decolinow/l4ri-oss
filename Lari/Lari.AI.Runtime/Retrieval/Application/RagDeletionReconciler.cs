using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Finishes document deletes that left a RAG document in the Deleting state: periodically asks the management service to
/// retry them for every tenant that is not deleted. Deleting is idempotent, so this is safe to run on every replica
/// without a coordination lease.
/// </summary>
public sealed class RagDeletionReconciler : BackgroundService
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(10);

    private readonly IRagManagementService _management;
    private readonly ITenantStore _tenantStore;
    private readonly ILogger<RagDeletionReconciler> _logger;
    private readonly TimeSpan _pollInterval;

    /// <summary>
    /// Creates the reconciler; it runs every <paramref name="pollInterval"/> (a default when <c>null</c>).
    /// </summary>
    public RagDeletionReconciler(
        IRagManagementService management,
        ITenantStore tenantStore,
        ILogger<RagDeletionReconciler> logger,
        TimeSpan? pollInterval = null)
    {
        _management = management;
        _tenantStore = tenantStore;
        _logger = logger;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "RAG deletion reconciliation failed.");
            }

            try
            {
                await Task.Delay(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Runs a single pass over every tenant. Exposed so tests can drive exactly one pass.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        var tenants = await _tenantStore.ListAsync(includeDeleted: false, cancellationToken);
        foreach (var tenant in tenants)
        {
            try
            {
                var completed = await _management.ReconcileDeletionsAsync(tenant.Id, cancellationToken);
                if (completed > 0)
                {
                    _logger.LogInformation(
                        "Finished {Count} pending RAG document deletes for tenant {TenantId}.",
                        completed,
                        tenant.Id);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "RAG deletion reconciliation failed for tenant {TenantId}; it is retried on the next pass.",
                    tenant.Id);
            }
        }
    }
}
