using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Retention;

/// <summary>
/// Enforces <see cref="MemoryGovernancePolicy.RetentionPeriod"/>: periodically finds
/// every tenant that opted into a retention window and deletes memory writes
/// older than it via <see cref="IMemoryService.DeleteAsync"/>. Deleting an
/// already-deleted or nonexistent memory is harmless, so this is safe to run
/// on every API/runtime instance without any coordination lease.
/// </summary>
public sealed class MemoryRetentionSweepService : BackgroundService
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(10);

    /// <summary>How long a search audit entry is kept: 90 days.</summary>
    public static readonly TimeSpan SearchAuditRetention = TimeSpan.FromDays(90);

    private readonly TimeSpan _searchAuditRetention;
    private const int BackendPageSize = 500;
    private const int ExpiredWritesPageSize = 500;

    private readonly IMemoryPolicyStore _policyStore;
    private readonly IMemoryAuditStore _auditStore;
    private readonly IMemoryService _memoryService;
    private readonly ILogger<MemoryRetentionSweepService> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly IReadOnlyList<IExpirableMemoryBackend> _expirableBackends;

    /// <summary>
    /// Creates the sweep over the stores and the memory service; it runs every 10 minutes unless a poll interval is given.
    /// </summary>
    public MemoryRetentionSweepService(
        IMemoryPolicyStore policyStore,
        IMemoryAuditStore auditStore,
        IMemoryService memoryService,
        ILogger<MemoryRetentionSweepService> logger,
        TimeSpan? pollInterval = null,
        IEnumerable<IMemoryBackend>? backends = null,
        MemorySearchAuditOptions? searchAudit = null)
    {
        _searchAuditRetention = searchAudit?.Retention ?? SearchAuditRetention;
        _expirableBackends = backends?.OfType<IExpirableMemoryBackend>().ToArray() ?? [];
        _policyStore = policyStore;
        _auditStore = auditStore;
        _memoryService = memoryService;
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
                await SweepExpiredMemoriesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Memory retention sweep failed.");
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

    /// <summary>
    /// Runs a single sweep. Exposed separately from <see cref="ExecuteAsync"/>
    /// so tests can invoke exactly one pass deterministically.
    /// </summary>
    /// <remarks>
    /// A memory is governed by the policy of the agent that wrote it: an agent-scoped policy replaces the tenant policy for that
    /// agent's memories (a <c>null</c> retention means "never expire"), and a memory whose writer is unknown follows the tenant
    /// policy. Every policy is read and applied inside its own tenant.
    /// </remarks>
    public async Task SweepExpiredMemoriesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        await PurgeOldSearchEntriesAsync(now, cancellationToken);
        var policies = await _policyStore.ListWithRetentionAsync(cancellationToken);
        var tenants = policies
            .Where(policy => policy.RetentionPeriod is not null)
            .GroupBy(policy => policy.TenantId, StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in tenants)
        {
            var tenantId = tenant.First().TenantId;
            try
            {
                await SweepTenantAsync(tenantId, tenant, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One tenant's failure never keeps the expired memories of the others.
                _logger.LogError(ex, "Memory retention sweep failed for tenant {TenantId}; it is retried on the next sweep.", tenantId);
            }
        }
    }

    /// <summary>The instant before which something is older than <paramref name="retention"/>; a retention longer than the calendar expires nothing.</summary>
    private static DateTimeOffset Cutoff(DateTimeOffset now, TimeSpan retention)
        => retention < now - DateTimeOffset.MinValue ? now - retention : DateTimeOffset.MinValue;

    private async Task SweepTenantAsync(
        string tenantId,
        IEnumerable<MemoryGovernancePolicy> tenant,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var retentions = tenant.Select(policy => policy.RetentionPeriod!.Value).Distinct().Order().ToArray();
        var effective = new Dictionary<string, TimeSpan?>();

        // The shortest retention is the widest net; each entry is then judged by its own effective retention.
        // Read page by page, oldest first, so a tenant with a long audit trail is never loaded whole.
        DateTimeOffset? afterTimestamp = null;
        Guid? afterId = null;
        while (true)
        {
            var page = await _auditStore.ListExpiredWritesPageAsync(
                tenantId, Cutoff(now, retentions[0]), ExpiredWritesPageSize, afterTimestamp, afterId, cancellationToken);
            foreach (var entry in page)
            {
                if (string.IsNullOrWhiteSpace(entry.MemoryId))
                {
                    continue;
                }

                var retention = await EffectiveRetentionAsync(tenantId, entry.AgentId, effective, cancellationToken);
                if (retention is { } period && entry.Timestamp < Cutoff(now, period))
                {
                    await DeleteExpiredAsync(entry.TenantId, entry.UserId, entry.MemoryId, cancellationToken);
                }
            }

            if (page.Count < ExpiredWritesPageSize)
            {
                break;
            }

            afterTimestamp = page[^1].Timestamp;
            afterId = page[^1].Id;
        }

        // Search excerpts carry no agent, so only the tenant-wide retention ages them out; a tenant without one keeps them.
        var tenantWide = tenant.FirstOrDefault(policy => policy.AgentId is null);
        if (tenantWide?.RetentionPeriod is { } searchRetention)
        {
            await RedactExpiredSearchDetailsAsync(tenantId, now, Cutoff(now, searchRetention), cancellationToken);
        }

        // A backend that can list its own expired memories also covers memories whose audit entries are gone
        // (an in-memory audit store starts empty after a restart). The backend cannot name the writer, so each
        // reference is attributed through its audit entry and listed once per distinct retention of the tenant.
        foreach (var backend in _expirableBackends)
        {
            foreach (var retention in retentions)
            {
                await SweepBackendAsync(backend, tenantId, Cutoff(now, retention), retention, effective, cancellationToken);
            }
        }
    }

    /// <summary>Search audit rows hold only a hash and a length; they are deleted after <see cref="SearchAuditRetention"/> in every tenant.</summary>
    private async Task PurgeOldSearchEntriesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var purged = await _auditStore.PurgeSearchEntriesAsync(now - _searchAuditRetention, cancellationToken);
            if (purged > 0)
            {
                _logger.LogInformation("Deleted {Count} memory search audit entries older than {Retention} days.", purged, _searchAuditRetention.TotalDays);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete old memory search audit entries; it is retried on the next sweep.");
        }
    }

    private async Task RedactExpiredSearchDetailsAsync(
        string tenantId, DateTimeOffset now, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        try
        {
            var redacted = await _auditStore.RedactSearchDetailsAsync(tenantId, userId: null, cutoff, now, cancellationToken);
            if (redacted > 0)
            {
                _logger.LogInformation(
                    "Redacted {Count} memory search excerpts of tenant {TenantId} after the retention period expired.",
                    redacted,
                    tenantId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to redact expired memory search excerpts of tenant {TenantId}; it is retried on the next sweep.",
                tenantId);
        }
    }

    private async Task<TimeSpan?> EffectiveRetentionAsync(
        string tenantId,
        AgentId? agentId,
        Dictionary<string, TimeSpan?> cache,
        CancellationToken cancellationToken)
    {
        // The empty key is the tenant-wide policy; agent ids are never empty.
        var key = agentId is null ? string.Empty : agentId.Value.ToString();
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var policy = await _policyStore.GetAsync(tenantId, agentId, cancellationToken);
        cache[key] = policy.RetentionPeriod;
        return policy.RetentionPeriod;
    }

    private async Task SweepBackendAsync(
        IExpirableMemoryBackend backend,
        string tenantId,
        DateTimeOffset cutoff,
        TimeSpan listedRetention,
        Dictionary<string, TimeSpan?> effective,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var page = await backend.ListExpiredAsync(tenantId, cutoff, BackendPageSize, cancellationToken);
                if (page.Count == 0)
                {
                    return;
                }

                var deleted = 0;
                foreach (var entry in page)
                {
                    if (!await IsExpiredForItsWriterAsync(tenantId, entry.MemoryId, listedRetention, effective, cancellationToken))
                    {
                        continue;
                    }

                    if (await DeleteExpiredAsync(entry.TenantId, entry.UserId, entry.MemoryId, cancellationToken))
                    {
                        deleted++;
                    }
                }

                // A page where nothing was removed would be listed again forever; the next sweep retries it.
                if (deleted == 0)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to list expired memories of tenant {TenantId} from {Backend}; it is retried on the next sweep.",
                tenantId,
                backend.GetType().Name);
        }
    }

    /// <summary>
    /// The memory is older than <paramref name="listedRetention"/>; it is deleted only when the retention that governs it
    /// (its writer's policy, or the tenant policy when the writer is unknown) is that short or shorter.
    /// </summary>
    private async Task<bool> IsExpiredForItsWriterAsync(
        string tenantId,
        string memoryId,
        TimeSpan listedRetention,
        Dictionary<string, TimeSpan?> effective,
        CancellationToken cancellationToken)
    {
        try
        {
            var written = await _auditStore.GetWriteEntryAsync(tenantId, memoryId, cancellationToken);
            var retention = await EffectiveRetentionAsync(tenantId, written?.AgentId, effective, cancellationToken);
            return retention is { } period && period <= listedRetention;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to resolve the policy of memory {MemoryId} for tenant {TenantId}; it is kept and retried on the next sweep.",
                memoryId,
                tenantId);
            return false;
        }
    }

    private async Task<bool> DeleteExpiredAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        try
        {
            var removed = await _memoryService.DeleteAsync(tenantId, userId, memoryId, cancellationToken);
            _logger.LogInformation(
                "Deleted memory {MemoryId} for tenant {TenantId} after retention period expired.",
                memoryId,
                tenantId);
            return removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to delete expired memory {MemoryId} for tenant {TenantId}; it is retried on the next sweep.",
                memoryId,
                tenantId);
            return false;
        }
    }
}
