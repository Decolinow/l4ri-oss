using System.Collections.Concurrent;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// Composes the answer of <c>GET /api/admin/system/status</c> from two separately cached parts: the tenant part (per tenant id) and
/// the host part (one key). The host part is only composed for a caller that holds the platform permission, and it lives in its own
/// cache, so a host figure cannot reach a caller without the permission by construction. Each contributor runs in parallel with a
/// timeout; one that throws or does not answer becomes an "unavailable" entry and never fails the call. The probes are read from the
/// <see cref="StatusProbeTracker"/>, never run here.
/// </summary>
public sealed class SystemStatusService(
    IServiceScopeFactory scopes,
    StatusProbeTracker probes,
    StatusOptions options,
    TimeProvider clock,
    ILogger<SystemStatusService>? logger = null)
{
    private const int MaxCachedTenants = 256;

    private readonly ConcurrentDictionary<string, Cached<TenantPart>> _tenantCache = new(StringComparer.Ordinal);
    private Cached<HostPart>? _hostCache;

    private sealed record Cached<T>(DateTimeOffset ExpiresAt, Lazy<Task<T>> Value);

    /// <summary>The tenant cards, the sections of the tenant contributors and what could not be collected.</summary>
    public sealed record TenantPart(
        SystemStatusTenantCards Cards,
        IReadOnlyDictionary<string, StatusSection> Sections,
        IReadOnlyList<StatusAttentionItem> Attention,
        IReadOnlyList<SystemStatusUnavailable> Unavailable);

    /// <summary>The host section, the sections of the host contributors and what could not be collected.</summary>
    public sealed record HostPart(
        SystemStatusHost Host,
        IReadOnlyDictionary<string, StatusSection> Sections,
        IReadOnlyList<StatusAttentionItem> Attention,
        IReadOnlyList<SystemStatusUnavailable> Unavailable);

    /// <summary>
    /// The answer for a caller. <paramref name="includeHost"/> is true only for a caller that holds <c>lari.platform.view</c>;
    /// otherwise the host part is neither read nor composed.
    /// </summary>
    public async Task<SystemStatusReport> GetAsync(string tenantId, bool includeHost, CancellationToken cancellationToken)
    {
        var tenant = await GetTenantPartAsync(tenantId, cancellationToken);
        var host = includeHost ? await GetHostPartAsync(cancellationToken) : null;

        var attention = tenant.Attention.Concat(host?.Attention ?? []).ToList();
        var unavailable = tenant.Unavailable.Concat(host?.Unavailable ?? []).ToList();
        return new SystemStatusReport(
            clock.GetUtcNow(),
            attention.OrderBy(item => item.Severity == "critical" ? 0 : 1).ToArray(),
            tenant.Cards.Providers,
            tenant.Cards.VectorStore,
            tenant.Cards.GraphStore,
            tenant.Cards.Budgets,
            DataOf<SystemStatusApprovals>(tenant.Sections, ApprovalsStatusContributor.SectionKey),
            host?.Host,
            HostWithheld: !includeHost,
            unavailable)
        {
            ScheduledTriggers = DataOf<IReadOnlyList<SystemStatusScheduledTrigger>>(tenant.Sections, ScheduledTriggersStatusContributor.SectionKey)
        };
    }

    /// <summary>
    /// The tenant part from the per-tenant cache (<c>CacheSeconds</c>; up to 256 tenants are kept, expired ones are dropped beyond that). Concurrent callers of one tenant share a single build; a failed build is evicted and the exception propagates.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="cancellationToken">Stops waiting for the build.</param>
    /// <returns>The cards, sections, attention items and unavailable entries of the tenant.</returns>
    public Task<TenantPart> GetTenantPartAsync(string tenantId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (_tenantCache.Count > MaxCachedTenants)
        {
            foreach (var stale in _tenantCache.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToList())
            {
                _tenantCache.TryRemove(stale, out _);
            }
        }

        var entry = _tenantCache.AddOrUpdate(
            tenantId,
            _ => NewEntry(() => BuildTenantPartAsync(tenantId), now),
            (_, existing) => existing.ExpiresAt > now ? existing : NewEntry(() => BuildTenantPartAsync(tenantId), now));
        return ReadAsync(entry, () => _tenantCache.TryRemove(new KeyValuePair<string, Cached<TenantPart>>(tenantId, entry)), cancellationToken);
    }

    /// <summary>
    /// The host part from the single host cache (<c>CacheSeconds</c>). Concurrent callers share a single build; a failed build is evicted and the exception propagates. Only call it for a caller that holds the platform permission.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the build.</param>
    /// <returns>The host section, its contributor sections, attention items and unavailable entries.</returns>
    public Task<HostPart> GetHostPartAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var current = Volatile.Read(ref _hostCache);
        if (current is null || current.ExpiresAt <= now)
        {
            var created = NewEntry(BuildHostPartAsync, now);
            Interlocked.CompareExchange(ref _hostCache, created, current);
            current = Volatile.Read(ref _hostCache)!;
        }

        var entry = current;
        return ReadAsync(entry, () => Interlocked.CompareExchange(ref _hostCache, null, entry), cancellationToken);
    }

    private Cached<T> NewEntry<T>(Func<Task<T>> build, DateTimeOffset now)
        => new(now.AddSeconds(options.CacheSeconds), new Lazy<Task<T>>(() => Task.Run(build), LazyThreadSafetyMode.ExecutionAndPublication));

    private static async Task<T> ReadAsync<T>(Cached<T> entry, Action evict, CancellationToken cancellationToken)
    {
        try
        {
            return await entry.Value.Value.WaitAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed build is not cached: the next call builds again.
            evict();
            throw;
        }
    }

    private async Task<TenantPart> BuildTenantPartAsync(string tenantId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var builder = scope.ServiceProvider.GetRequiredService<SystemStatusBuilder>();
        var cards = await builder.BuildTenantAsync(tenantId, CancellationToken.None);
        var (sections, unavailable) = await CollectAsync(scope.ServiceProvider, StatusScope.Tenant, tenantId);
        var attention = cards.Attention.Concat(sections.Values.SelectMany(section => section.Attention)).ToList();
        return new TenantPart(cards, sections, attention, unavailable);
    }

    private async Task<HostPart> BuildHostPartAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var builder = scope.ServiceProvider.GetRequiredService<SystemStatusBuilder>();
        var (host, baseAttention) = builder.BuildHostBase();
        var (sections, unavailable) = await CollectAsync(scope.ServiceProvider, StatusScope.Host, tenantId: "default");
        var composed = host with
        {
            Health = new SystemStatusHealth(options.ProbePeriodSeconds, LastHealthyIsSinceProcessStart: true, probes.Snapshot()),
            Thresholds = options.Thresholds,
            Retention = DataOf<List<SystemStatusRetentionRow>>(sections, RetentionStatusContributor.SectionKey),
            Limits = DataOf<SystemStatusLimits>(sections, LimitsStatusContributor.SectionKey),
            Extraction = DataOf<SystemStatusExtraction>(sections, ExtractionStatusContributor.SectionKey),
            Backup = DataOf<SystemStatusBackup>(sections, BackupStatusContributor.SectionKey)
        };
        var attention = baseAttention
            .Concat(sections.Values.SelectMany(section => section.Attention))
            .Concat(StatusAttentionRules.ForHost(composed, clock.GetUtcNow()))
            .ToList();
        return new HostPart(composed, sections, attention, unavailable);
    }

    /// <summary>The typed data of a section, or null when the contributor did not answer.</summary>
    private static T? DataOf<T>(IReadOnlyDictionary<string, StatusSection> sections, string key) where T : class
        => sections.TryGetValue(key, out var section) ? section.Data as T : null;

    private async Task<(IReadOnlyDictionary<string, StatusSection> Sections, IReadOnlyList<SystemStatusUnavailable> Unavailable)> CollectAsync(
        IServiceProvider services, StatusScope scope, string tenantId)
    {
        var contributors = services.GetServices<ISystemStatusContributor>().Where(contributor => contributor.Scope == scope).ToList();
        var context = new StatusContext(tenantId, clock.GetUtcNow(), options.Thresholds);
        var timeout = TimeSpan.FromSeconds(options.ContributorTimeoutSeconds);
        var results = await Task.WhenAll(contributors.Select(contributor => RunAsync(contributor, context, timeout)));

        var sections = new Dictionary<string, StatusSection>(StringComparer.Ordinal);
        var unavailable = new List<SystemStatusUnavailable>();
        foreach (var (key, section, reason) in results)
        {
            if (section is not null)
            {
                sections[key] = section;
            }
            else
            {
                unavailable.Add(new SystemStatusUnavailable(key, reason!));
            }
        }

        return (sections, unavailable);
    }

    private async Task<(string Key, StatusSection? Section, string? Reason)> RunAsync(
        ISystemStatusContributor contributor, StatusContext context, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            // WaitAsync returns on time even for a contributor that ignores its token.
            var section = await contributor.CollectAsync(context, cts.Token).AsTask().WaitAsync(timeout);
            return (contributor.Key, section, null);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            logger?.LogWarning("Status contributor {Key} did not answer within {Seconds} seconds.", contributor.Key, timeout.TotalSeconds);
            return (contributor.Key, null, $"timed out after {timeout.TotalSeconds:0.##} seconds");
        }
        catch (Exception exception)
        {
            // The message is logged, not returned: it can name a host or a path.
            logger?.LogWarning(exception, "Status contributor {Key} failed.", contributor.Key);
            return (contributor.Key, null, "could not be collected");
        }
    }
}
