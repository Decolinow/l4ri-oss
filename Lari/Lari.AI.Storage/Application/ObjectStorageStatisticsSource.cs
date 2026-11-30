using System.Diagnostics;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Storage.Application;

/// <summary>
/// The object storage card of the Storage and health view (host scope only). One row per registered provider: the files and bytes of the
/// provider's listing (up to <c>System:Status:ObjectListingMaxObjects</c> objects, then "truncated") and the usages that resolve to it by
/// the host definition (<c>Modules:storage:Bindings:{usage}</c>, else <c>Modules:storage:DefaultProvider</c>, else <c>storage-local</c>).
/// A provider without the <see cref="IObjectStorageStatistics"/> capability is "not supported", not an error. Objects are reported per
/// provider, not per usage, until each usage has its own key prefix. Providers and usages are named; no path, bucket or key leaves.
/// </summary>
public sealed class ObjectStorageStatisticsSource(
    IStorageProviderRegistry registry,
    IConfiguration configuration,
    int maxObjects = ObjectStorageStatisticsSource.DefaultMaxObjects) : IStorageStatisticsSource
{
    /// <summary>Default most objects, 100,000, counted per provider when collecting statistics.</summary>
    public const int DefaultMaxObjects = 100_000;

    /// <inheritdoc />
    public string Key => "object-storage";

    /// <inheritdoc />
    public string DisplayName => "Object storage";

    /// <inheritdoc />
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!context.IncludeHost)
        {
            return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, [], null, [], null, 0);
        }

        var usagesByProvider = StorageUsages.Known
            .Where(usage => !usage.DeprecatedAlias)
            .Select(usage => (usage, provider: StorageUsageResolver.HostProviderNameFor(configuration, usage.Usage)))
            .GroupBy(pair => pair.provider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.usage.Usage).ToArray(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        long files = 0, bytes = 0;
        var unsupported = 0;
        var failed = 0;
        var anyTruncated = false;
        foreach (var provider in registry.All.OrderBy(provider => provider.ProviderName, StringComparer.OrdinalIgnoreCase))
        {
            var usages = usagesByProvider.TryGetValue(provider.ProviderName, out var names) ? string.Join(", ", names) : string.Empty;
            var statistics = Capability(provider);
            string status;
            ObjectStorageStatistics? counted = null;
            if (statistics is null)
            {
                status = "not supported";
                unsupported++;
            }
            else
            {
                try
                {
                    counted = await statistics.GetStatisticsAsync(null, maxObjects, cancellationToken);
                    status = counted.Truncated ? "truncated" : "counted";
                    files += counted.Files;
                    bytes += counted.Bytes;
                    anyTruncated |= counted.Truncated;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The message can name a bucket or an endpoint: the row says only that the listing failed.
                    status = "unavailable";
                    failed++;
                }
            }

            rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["provider"] = provider.ProviderName,
                ["files"] = counted?.Files,
                ["bytes"] = counted?.Bytes,
                ["status"] = status,
                ["usages"] = usages
            });
        }

        var table = new StorageTable(
            "providers", "Providers",
            [
                new StorageColumn("provider", "Provider", null),
                new StorageColumn("files", "Files", StorageUnit.Count),
                new StorageColumn("bytes", "Size", StorageUnit.Bytes),
                new StorageColumn("status", "Listing", null),
                new StorageColumn("usages", "Usages that resolve to it", null)
            ],
            rows, anyTruncated, StatusScope.Host);
        IReadOnlyList<StorageMetric> totals =
        [
            new StorageMetric("files", "Files", files, StorageUnit.Count, StatusScope.Host),
            new StorageMetric("bytes", "Size", bytes, StorageUnit.Bytes, StatusScope.Host)
        ];

        var state = failed > 0 ? StorageSourceState.Partial : StorageSourceState.Ok;
        var severity = failed > 0 ? StatusSeverity.Amber : StatusSeverity.Ok;
        var notes = new List<string>();
        if (unsupported > 0)
        {
            notes.Add("A provider that cannot list sizes is shown as not supported.");
        }

        if (anyTruncated)
        {
            notes.Add($"A listing stops after {maxObjects:N0} objects; the figures of a truncated provider are lower bounds.");
        }

        notes.Add("Objects are reported per provider, not per usage.");
        return new StorageSourceStatistics(Key, DisplayName, state, severity, totals, null, [table], string.Join(" ", notes), clock.ElapsedMilliseconds);
    }

    /// <summary>The statistics capability of a provider as the registry hands it out: directly, or through the base-path decorator.</summary>
    private static IObjectStorageStatistics? Capability(IObjectStorage provider)
        => provider switch
        {
            PrefixedObjectStorage prefixed => prefixed.Statistics,
            IObjectStorageStatistics direct => direct,
            _ => null
        };
}
