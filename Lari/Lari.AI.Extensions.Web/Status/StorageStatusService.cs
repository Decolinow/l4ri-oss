using System.Collections.Concurrent;
using System.Diagnostics;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>The answer of <c>GET /api/admin/system/storage</c>: the tenant part for every administrator, the host part for the platform permission.</summary>
public sealed record StorageStatusReport(
    DateTimeOffset AsOf,
    int CacheSeconds,
    DateTimeOffset RefreshAllowedAt,
    StorageStatusPart Tenant,
    StorageStatusPart? Host,
    bool HostWithheld);

/// <summary>The cards of one part (the sources that have something in that scope).</summary>
public sealed record StorageStatusPart(IReadOnlyList<StorageSourceView> Sources);

/// <summary>One card as it leaves the API: the scope of each figure is decided by the part it sits in, so it is not repeated.</summary>
public sealed record StorageSourceView(
    string Key,
    string DisplayName,
    string State,
    string Severity,
    long DurationMs,
    string? Note,
    IReadOnlyList<StorageMetricView> Totals,
    StorageLimitView? Limit,
    IReadOnlyList<StorageTableView> Tables);

/// <summary>One headline figure of a storage card.</summary>
/// <param name="Key">Stable id of the figure.</param>
/// <param name="Label">Text to show.</param>
/// <param name="Value">The figure, in <paramref name="Unit"/>.</param>
/// <param name="Unit">One of the <see cref="StorageUnit"/> words (<c>count</c>, <c>bytes</c>, <c>percent</c>).</param>
public sealed record StorageMetricView(string Key, string Label, double Value, string Unit);

/// <summary>The usage of a card against its limit (rendered as a meter).</summary>
/// <param name="Label">What the limit is of (for example a volume).</param>
/// <param name="Used">The amount used, in <paramref name="Unit"/>.</param>
/// <param name="Max">The limit, in <paramref name="Unit"/>.</param>
/// <param name="Unit">One of the <see cref="StorageUnit"/> words.</param>
public sealed record StorageLimitView(string Label, double Used, double Max, string Unit);

/// <summary>A table of a storage card.</summary>
/// <param name="Key">Stable id of the table.</param>
/// <param name="Title">Heading to show.</param>
/// <param name="Columns">The columns, in display order.</param>
/// <param name="Rows">The rows, each keyed by column key.</param>
/// <param name="Truncated">True when the source stopped listing at its cap, so the rows are not complete.</param>
public sealed record StorageTableView(
    string Key,
    string Title,
    IReadOnlyList<StorageColumn> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    bool Truncated);

/// <summary>The outcome of a refresh: the new report, or how long until another refresh is accepted.</summary>
public sealed record StorageRefreshResult(StorageStatusReport? Report, TimeSpan? RetryAfter);

/// <summary>
/// Composes the Storage and health answer from every registered <see cref="IStorageStatisticsSource"/>. Two parts are collected and cached
/// separately, for <c>System:Status:StorageCacheSeconds</c> (10 minutes): the tenant part per tenant (called with the tenant scope only) and
/// the host part once (called with the host scope only, and only ever collected for a caller that holds the platform permission), so a
/// host figure cannot reach a caller without the permission and one tenant's rows cannot reach another. Each source runs in parallel with
/// a timeout (<c>StorageSourceTimeoutSeconds</c>, 10 seconds); one that throws or does not answer becomes an <c>unavailable</c> card with a
/// fixed note (the exception is logged, never returned: it can name a host, a bucket or a path) and never fails the call. The service keeps
/// the items of the scope of the part, whatever a source returned. A refresh recomputes the parts the caller may see and is accepted once per
/// <c>StorageRefreshIntervalSeconds</c> (a minute) per part and per tenant.
/// </summary>
public sealed class StorageStatusService(
    IServiceScopeFactory scopes,
    StatusOptions options,
    TimeProvider clock,
    ILogger<StorageStatusService>? logger = null)
{
    private const int MaxCachedTenants = 256;
    private const string HostKey = "host";
    private const string UnavailableNote = "The statistics could not be collected.";
    private const string TimedOutNote = "The statistics did not answer in time.";
    private const string InMemoryNote = "Persistence is in memory: there is no database to measure.";

    // The order of the cards: the stores first, then the files.
    private static readonly string[] CardOrder =
        ["persistence", "mongodb", "postgresql", "rag", "qdrant", "neo4j", "redis", "object-storage", "disk"];

    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _refreshedAt = new(StringComparer.Ordinal);

    private sealed record Cached(DateTimeOffset ExpiresAt, Lazy<Task<Part>> Value);

    private sealed record Part(DateTimeOffset CollectedAt, IReadOnlyList<StorageSourceView> Sources);

    /// <summary>
    /// The storage figures for a caller. The tenant part is served from the cache of the tenant (collected on a miss; concurrent callers share one collection), the host part from the single host cache and only when <paramref name="includeHost"/> is true. A failed collection is not cached and the exception propagates.
    /// </summary>
    /// <param name="tenantId">The tenant of the caller.</param>
    /// <param name="includeHost">True only for a caller with the platform permission.</param>
    /// <param name="cancellationToken">Stops waiting for the collection (the collection itself continues for other callers).</param>
    /// <returns>The report; <c>HostWithheld</c> is the negation of <paramref name="includeHost"/>.</returns>
    public async Task<StorageStatusReport> GetAsync(string tenantId, bool includeHost, CancellationToken cancellationToken)
    {
        var tenant = await PartAsync(TenantKey(tenantId), () => CollectTenantAsync(tenantId), cancellationToken);
        var host = includeHost ? await PartAsync(HostKey, CollectHostAsync, cancellationToken) : null;
        return Compose(tenantId, includeHost, tenant, host);
    }

    /// <summary>Recomputes the parts the caller may see, unless one of them was refreshed less than a minute ago.</summary>
    public async Task<StorageRefreshResult> RefreshAsync(string tenantId, bool includeHost, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var interval = TimeSpan.FromSeconds(options.StorageRefreshIntervalSeconds);
        var keys = Keys(tenantId, includeHost);
        var wait = keys
            .Select(key => _refreshedAt.TryGetValue(key, out var last) ? last + interval - now : TimeSpan.Zero)
            .Max();
        if (wait > TimeSpan.Zero)
        {
            return new StorageRefreshResult(null, wait);
        }

        foreach (var key in keys)
        {
            _refreshedAt[key] = now;
            _cache.TryRemove(key, out _);
        }

        return new StorageRefreshResult(await GetAsync(tenantId, includeHost, cancellationToken), null);
    }

    /// <summary>
    /// The install-wide cards as they were last collected, without collecting anything: <c>null</c> when nothing has collected them yet
    /// (neither a caller with the platform permission nor the metrics of the stores), when the build failed, or when the figures are older
    /// than twice the cache time.
    /// The metrics of the stores (<c>lari.store.size_bytes</c>, <c>lari.store.objects</c>) read this and never cause a collection.
    /// </summary>
    public IReadOnlyList<StorageSourceView>? PeekHostSources()
    {
        if (!_cache.TryGetValue(HostKey, out var cached)
            || !cached.Value.IsValueCreated
            || !cached.Value.Value.IsCompletedSuccessfully)
        {
            return null;
        }

        var part = cached.Value.Value.Result;
        return clock.GetUtcNow() - part.CollectedAt <= TimeSpan.FromSeconds(options.StorageCacheSeconds * 2L) ? part.Sources : null;
    }

    internal TimeProvider Clock => clock;

    internal TimeSpan HostCachePeriod => TimeSpan.FromSeconds(options.StorageCacheSeconds);

    /// <summary>Collects the install-wide cards, or joins the collection the cache already holds.</summary>
    internal Task CollectHostSourcesAsync(CancellationToken cancellationToken) => PartAsync(HostKey, CollectHostAsync, cancellationToken);

    private static string TenantKey(string tenantId) => "tenant:" + tenantId;

    private static string[] Keys(string tenantId, bool includeHost)
        => includeHost ? [TenantKey(tenantId), HostKey] : [TenantKey(tenantId)];

    private StorageStatusReport Compose(string tenantId, bool includeHost, Part tenant, Part? host)
    {
        var now = clock.GetUtcNow();
        var interval = TimeSpan.FromSeconds(options.StorageRefreshIntervalSeconds);
        var allowedAt = Keys(tenantId, includeHost)
            .Select(key => _refreshedAt.TryGetValue(key, out var last) ? last + interval : DateTimeOffset.MinValue)
            .Max();
        var asOf = host is null || tenant.CollectedAt < host.CollectedAt ? tenant.CollectedAt : host.CollectedAt;
        return new StorageStatusReport(
            asOf,
            options.StorageCacheSeconds,
            allowedAt < asOf ? asOf : allowedAt,
            new StorageStatusPart(tenant.Sources),
            host is null ? null : new StorageStatusPart(host.Sources),
            HostWithheld: !includeHost);
    }

    private Task<Part> PartAsync(string key, Func<Task<Part>> build, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (_cache.Count > MaxCachedTenants)
        {
            foreach (var stale in _cache.Where(entry => entry.Value.ExpiresAt <= now && entry.Key != HostKey).Select(entry => entry.Key).ToList())
            {
                _cache.TryRemove(stale, out _);
            }
        }

        var entry = _cache.AddOrUpdate(
            key,
            _ => NewEntry(build, now),
            (_, existing) => existing.ExpiresAt > now ? existing : NewEntry(build, now));
        return ReadAsync(entry, () => _cache.TryRemove(new KeyValuePair<string, Cached>(key, entry)), cancellationToken);
    }

    private Cached NewEntry(Func<Task<Part>> build, DateTimeOffset now)
        => new(now.AddSeconds(options.StorageCacheSeconds), new Lazy<Task<Part>>(() => Task.Run(build), LazyThreadSafetyMode.ExecutionAndPublication));

    private static async Task<Part> ReadAsync(Cached entry, Action evict, CancellationToken cancellationToken)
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

    private async Task<Part> CollectTenantAsync(string tenantId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = new StorageStatisticsContext(tenantId, IncludeHost: false, clock.GetUtcNow(), options.Thresholds, IncludeTenant: true);
        var cards = await CollectAsync(scope.ServiceProvider, context);
        return new Part(clock.GetUtcNow(), Order(cards.Select(card => View(card, StatusScope.Tenant)).OfType<StorageSourceView>()));
    }

    private async Task<Part> CollectHostAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = new StorageStatisticsContext("default", IncludeHost: true, clock.GetUtcNow(), options.Thresholds, IncludeTenant: false);
        var cards = (await CollectAsync(scope.ServiceProvider, context)).Select(card => View(card, StatusScope.Host)).OfType<StorageSourceView>().ToList();
        if (IsInMemory(scope.ServiceProvider))
        {
            // In-memory persistence has no source (nothing to measure): the card says so instead of leaving a gap.
            cards.Add(new StorageSourceView(
                "persistence", "Persistence", StorageSourceState.NotConfigured, StatusSeverity.Ok.ToWire(), 0, InMemoryNote, [], null, []));
        }

        return new Part(clock.GetUtcNow(), Order(cards));
    }

    private static bool IsInMemory(IServiceProvider services)
        => services.GetService<SystemStatusBuilder>() is { } builder && builder.BuildHostBase().Host.Persistence.Backend == "memory";

    private static IReadOnlyList<StorageSourceView> Order(IEnumerable<StorageSourceView> cards)
        => cards
            .OrderBy(card => Array.IndexOf(CardOrder, card.Key) is var index and >= 0 ? index : CardOrder.Length)
            .ThenBy(card => card.Key, StringComparer.Ordinal)
            .ToArray();

    private async Task<IReadOnlyList<StorageSourceStatistics>> CollectAsync(IServiceProvider services, StorageStatisticsContext context)
    {
        var sources = services.GetServices<IStorageStatisticsSource>().ToList();
        var timeout = TimeSpan.FromSeconds(options.StorageSourceTimeoutSeconds);
        return await Task.WhenAll(sources.Select(source => RunAsync(source, context, timeout)));
    }

    private async Task<StorageSourceStatistics> RunAsync(IStorageStatisticsSource source, StorageStatisticsContext context, TimeSpan timeout)
    {
        var clockWatch = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            // WaitAsync returns on time even for a source that ignores its token.
            var card = await source.CollectAsync(context, cts.Token).AsTask().WaitAsync(timeout);
            return card with { Key = source.Key, DisplayName = source.DisplayName, DurationMs = clockWatch.ElapsedMilliseconds };
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            logger?.LogWarning("Storage statistics source {Key} did not answer within {Seconds} seconds.", source.Key, timeout.TotalSeconds);
            return StorageSourceStatistics.Without(
                source.Key, source.DisplayName, StorageSourceState.Unavailable, TimedOutNote, StatusSeverity.Red, clockWatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            // The message is logged, not returned: it can name a host, a bucket or a path.
            logger?.LogWarning(exception, "Storage statistics source {Key} failed.", source.Key);
            return StorageSourceStatistics.Without(
                source.Key, source.DisplayName, StorageSourceState.Unavailable, UnavailableNote, StatusSeverity.Red, clockWatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// The card as it is shown in a part: only the items of that scope. A source with nothing in the scope is left out (a host-only source in
    /// the tenant part), except one that failed or is not configured, which is shown so the gap is explained. The note of a source that
    /// has nothing in the scope is dropped with it.
    /// </summary>
    private static StorageSourceView? View(StorageSourceStatistics card, StatusScope scope)
    {
        var totals = card.Totals.Where(metric => metric.Scope == scope).Select(metric => new StorageMetricView(metric.Key, metric.Label, metric.Value, metric.Unit)).ToArray();
        var tables = card.Tables.Where(table => table.Scope == scope).Select(table => new StorageTableView(table.Key, table.Title, table.Columns, table.Rows, table.Truncated)).ToArray();
        var limit = card.Limit is { } found && found.Scope == scope ? new StorageLimitView(found.Label, found.Used, found.Max, found.Unit) : null;
        var hasItems = totals.Length > 0 || tables.Length > 0 || limit is not null;
        var explained = card.State is StorageSourceState.Unavailable or StorageSourceState.NotConfigured;
        if (!hasItems && !explained)
        {
            return null;
        }

        return new StorageSourceView(
            card.Key, card.DisplayName, card.State, card.Severity.ToWire(), card.DurationMs, card.Note, totals, limit, tables);
    }
}
