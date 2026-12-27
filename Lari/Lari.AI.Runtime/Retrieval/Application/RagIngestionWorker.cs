using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Resumes document ingestion that a crash, a restart or a transient failure left <c>Processing</c>: every poll interval it
/// asks the management service to run one recovery pass for every active tenant
/// (<see cref="IRagManagementService.RecoverIngestionAsync"/>). A document is claimed with a lease before it runs, so any
/// number of replicas can run this worker over the same catalog and each document is indexed by one of them; a document
/// that a live request is still indexing carries a live claim and is left alone.
/// </summary>
public sealed class RagIngestionWorker : BackgroundService
{
    private readonly IRagManagementService _management;
    private readonly ITenantStore _tenantStore;
    private readonly ILogger<RagIngestionWorker> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly RagIngestionSignal _signal;
    private readonly bool _ownsSignal;

    /// <param name="signal">
    /// The in-process wake-up that the management service notifies after it queued a document (background ingestion).
    /// When omitted the worker owns a private one, which only <see cref="Wake"/> can trigger.
    /// </param>
    public RagIngestionWorker(
        IRagManagementService management,
        ITenantStore tenantStore,
        ILogger<RagIngestionWorker> logger,
        TimeSpan? pollInterval = null,
        RagIngestionSignal? signal = null)
    {
        _management = management;
        _tenantStore = tenantStore;
        _logger = logger;
        _pollInterval = pollInterval ?? new RagIngestionOptions().PollInterval;
        _ownsSignal = signal is null;
        _signal = signal ?? new RagIngestionSignal();
    }

    /// <summary>Asks the worker to run a pass now instead of waiting for the next poll (for example after an upload).</summary>
    public void Wake() => _signal.Notify();

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (NotSupportedException exception)
            {
                _logger.LogWarning(
                    exception,
                    "The RAG catalog or management service does not support ingestion recovery; the ingestion worker " +
                    "does not run. Documents left Processing by a crash are not resumed.");
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "RAG ingestion recovery failed.");
            }

            try
            {
                await _signal.WaitAsync(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs a single pass over every active tenant and returns the number of documents that became <c>Ready</c>. Exposed so tests
    /// can drive exactly one pass. A tenant whose pass fails is logged and does not stop the others; a
    /// <see cref="NotSupportedException"/> (a catalog without claims) propagates.
    /// </summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken = default)
    {
        var recovered = 0;
        var tenants = await _tenantStore.ListAsync(includeDeleted: false, cancellationToken);
        // Indexing calls an embedding model: the documents of a suspended tenant wait until it is active again.
        foreach (var tenant in tenants.Where(tenant => tenant.Status == TenantStatus.Active))
        {
            try
            {
                recovered += await _management.RecoverIngestionAsync(tenant.Id, cancellationToken);
            }
            catch (NotSupportedException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "RAG ingestion recovery failed for tenant {TenantId}; it is retried on the next pass.",
                    tenant.Id);
            }
        }

        return recovered;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (_ownsSignal)
        {
            _signal.Dispose();
        }

        base.Dispose();
    }
}
