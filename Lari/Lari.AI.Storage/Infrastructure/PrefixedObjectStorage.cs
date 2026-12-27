using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// The only code that prefixes storage keys. Wraps an <see cref="IObjectStorage"/> so that every logical key a
/// consumer uses is stored as <c>&lt;prefix&gt;/&lt;key&gt;</c>; keys that come back (from put, get, info and
/// list) are logical again, so keys saved in documents stay portable. Applied twice: the provider registry wraps
/// each provider with its <c>BasePath</c>, and the usage resolver wraps what it returns with the tenant segment.
/// An empty prefix only hides <c>hiddenKey</c> (the layout marker) from listings.
/// </summary>
public sealed class PrefixedObjectStorage : IObjectStorage
{
    private readonly IObjectStorage _inner;
    private readonly string _prefix;
    private readonly string? _hiddenKey;

    /// <summary>
    /// Creates the wrapper over <paramref name="inner"/>; <paramref name="prefix"/> is trimmed of <c>/</c> and <paramref name="hiddenKey"/> is left out of listings.
    /// </summary>
    public PrefixedObjectStorage(IObjectStorage inner, string prefix, string? hiddenKey = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _prefix = (prefix ?? string.Empty).Trim('/');
        _hiddenKey = hiddenKey;
        Statistics = inner is IObjectStorageStatistics statistics ? new PrefixedStatistics(this, statistics) : null;
    }

    /// <summary>
    /// The statistics capability of the wrapped provider, counted under this decorator's prefix and without the layout marker; null when
    /// the provider cannot report sizes (the decorator does not claim a capability its provider lacks).
    /// </summary>
    public IObjectStorageStatistics? Statistics { get; }

    private sealed class PrefixedStatistics(PrefixedObjectStorage owner, IObjectStorageStatistics inner) : IObjectStorageStatistics
    {
        public async Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
        {
            var innerPrefix = owner._prefix.Length == 0 ? prefix : $"{owner._prefix}/{prefix}";
            var counted = await inner.GetStatisticsAsync(innerPrefix, maxObjects, cancellationToken).ConfigureAwait(false);
            if (counted.Truncated || owner._hiddenKey is null || (prefix is { Length: > 0 } && !owner._hiddenKey.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return counted;
            }

            // The layout marker is the provider's bookkeeping, not an object of a usage: it is counted by the listing and taken out again.
            var marker = await ((IObjectStorage)owner._inner).GetInfoAsync(owner.Full(owner._hiddenKey, allowHidden: true), cancellationToken).ConfigureAwait(false);
            return marker is null ? counted : counted with { Files = Math.Max(0, counted.Files - 1), Bytes = Math.Max(0, counted.Bytes - marker.SizeBytes) };
        }
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <summary>The prefix this decorator adds (empty when it only hides the marker).</summary>
    public string Prefix => _prefix;

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var logical = StorageKeyValidator.Validate(obj.Key);
        var stored = await _inner.PutAsync(obj with { Key = Full(logical) }, cancellationToken).ConfigureAwait(false);
        return Logical(stored, logical);
    }

    /// <inheritdoc />
    public async Task<string> PutAsync(
        Stream content,
        string key,
        string contentType,
        long sizeBytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        var logical = StorageKeyValidator.Validate(key);
        var stored = await _inner.PutAsync(content, Full(logical), contentType, sizeBytes, fileName, cancellationToken)
            .ConfigureAwait(false);
        return Logical(stored, logical);
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var logical = StorageKeyValidator.Validate(key);
        var obj = await _inner.GetAsync(Full(logical), cancellationToken).ConfigureAwait(false);
        return obj is null ? null : obj with { Key = Logical(obj.Key, logical) };
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
        => _inner.OpenReadAsync(Full(StorageKeyValidator.Validate(key)), cancellationToken);

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
        => _inner.OpenReadAsync(Full(StorageKeyValidator.Validate(key)), offset, length, cancellationToken);

    /// <inheritdoc />
    public async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var logical = StorageKeyValidator.Validate(key);
        var info = await _inner.GetInfoAsync(Full(logical), cancellationToken).ConfigureAwait(false);
        return info is null ? null : info with { Key = Logical(info.Key, logical) };
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
        => _inner.DeleteAsync(Full(StorageKeyValidator.Validate(key)), cancellationToken);

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => _inner.ExistsAsync(Full(StorageKeyValidator.Validate(key)), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var innerPrefix = _prefix.Length == 0 ? prefix : $"{_prefix}/{prefix}";
        var keys = await _inner.ListAsync(innerPrefix, cancellationToken).ConfigureAwait(false);

        var result = new List<string>(keys.Count);
        foreach (var key in keys)
        {
            string logical;
            if (_prefix.Length == 0)
            {
                logical = key;
            }
            else if (key.StartsWith(_prefix + "/", StringComparison.Ordinal))
            {
                logical = key[(_prefix.Length + 1)..];
            }
            else
            {
                continue; // never an object outside the prefix
            }

            if (logical.Length == 0 || string.Equals(logical, _hiddenKey, StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(logical);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        if (_prefix.Length == 0)
        {
            var first = await _inner.FindAnyObjectKeyAsync(excludeKey ?? _hiddenKey, cancellationToken).ConfigureAwait(false);
            return first;
        }

        // Scoped to the prefix: the inner port has no prefix parameter, so this lists the prefix (not used on a hot path).
        var keys = await ListAsync(null, cancellationToken).ConfigureAwait(false);
        return keys.FirstOrDefault(key => !string.Equals(key, excludeKey, StringComparison.Ordinal));
    }

    /// <inheritdoc />
    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
        => _inner.TryGetPublicUrlAsync(Full(StorageKeyValidator.Validate(key)), expiresIn, cancellationToken);

    private string Full(string logicalKey, bool allowHidden = false)
    {
        if (!allowHidden && string.Equals(logicalKey, _hiddenKey, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Storage key '{logicalKey}' is reserved by the storage layout.", nameof(logicalKey));
        }

        return _prefix.Length == 0 ? logicalKey : $"{_prefix}/{logicalKey}";
    }

    private string Logical(string storedKey, string fallbackLogicalKey)
    {
        if (_prefix.Length == 0)
        {
            return storedKey;
        }

        return storedKey.StartsWith(_prefix + "/", StringComparison.Ordinal)
            ? storedKey[(_prefix.Length + 1)..]
            : fallbackLogicalKey;
    }
}
