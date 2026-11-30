namespace Lari.AI.Storage.Ports;

/// <summary>
/// An optional capability of an <see cref="IObjectStorage"/>: the number of objects and their total size under a prefix, read from the
/// provider's own listing (a directory walk, <c>ListObjectsV2</c> pages, a blob or object listing), never one call per key. It is a
/// separate interface, not a member of <see cref="IObjectStorage"/>, because a provider that cannot list sizes cheaply reports "not
/// supported" and the Storage and health view says so. The provider counts objects, not its own bookkeeping files (the local provider
/// skips its sidecar and temporary files).
/// </summary>
public interface IObjectStorageStatistics
{
    /// <summary>
    /// Counts the objects under <paramref name="prefix"/> (all of them when null), stopping after <paramref name="maxObjects"/>:
    /// the result is then <see cref="ObjectStorageStatistics.Truncated"/> and holds what was counted.
    /// </summary>
    Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default);
}

/// <summary>Objects and bytes counted under a prefix; <paramref name="Truncated"/> when the listing stopped at the cap.</summary>
public sealed record ObjectStorageStatistics(long Files, long Bytes, bool Truncated);
