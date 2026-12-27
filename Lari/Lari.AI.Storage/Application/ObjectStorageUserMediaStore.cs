using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Storage.Application;

/// <summary>
/// <see cref="IUserMediaStore"/> over the provider that <see cref="IStorageUsageResolver"/> selects for the
/// <see cref="StorageUsages.UserMedia"/> usage, with the index in an <see cref="IUserMediaRecordStore"/>. Expiry is checked against
/// the injected <see cref="TimeProvider"/> on every read, so a record past <c>ExpiresAt</c> fails before the sweeper removes it.
/// </summary>
public sealed class ObjectStorageUserMediaStore : IUserMediaStore
{
    private static readonly TimeSpan MinAccessTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxAccessTtl = TimeSpan.FromHours(1);

    private readonly IStorageUsageResolver _resolver;
    private readonly IUserMediaRecordStore _records;
    private readonly UserMediaOptions _options;
    private readonly IUserMediaTokenProtector? _tokens;
    private readonly TimeProvider _time;
    private readonly ILogger<ObjectStorageUserMediaStore>? _logger;

    // Uploads of one owner check the quota one at a time and count the uploads still in flight, so a parallel upload at the limit is
    // refused before its bytes are written. The gates are shared by owner hash. This check is a shortcut: the record store checks the
    // quota again as part of the insert (InsertWithinQuotaAsync), which is what holds across replicas.
    private readonly SemaphoreSlim[] _quotaGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly Dictionary<string, (int Items, long Bytes)> _reserved = new(StringComparer.Ordinal);

    /// <summary>Creates the store.</summary>
    /// <param name="resolver">Resolves the provider of the <c>user-media</c> usage for a tenant.</param>
    /// <param name="records">The index.</param>
    /// <param name="options">The validated <c>Lari:UserMedia:*</c> settings.</param>
    /// <param name="tokens">Seals host access tokens; without it only provider signed URLs can be issued.</param>
    /// <param name="time">The clock; <see langword="null"/> uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">Logger for sweeper failures; may be <see langword="null"/>.</param>
    public ObjectStorageUserMediaStore(
        IStorageUsageResolver resolver,
        IUserMediaRecordStore records,
        UserMediaOptions options,
        IUserMediaTokenProtector? tokens = null,
        TimeProvider? time = null,
        ILogger<ObjectStorageUserMediaStore>? logger = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tokens = tokens;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<UserMediaRecord> PutAsync(
        string tenantId,
        string ownerUserId,
        UserMediaPutRequest request,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(request.ContentType) || !request.ContentType.Contains('/'))
        {
            throw new ArgumentException("The content type must look like type/subtype.", nameof(request));
        }

        if (request.SizeBytes < 1)
        {
            throw new ArgumentException("The declared size must be at least 1 byte.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            throw new ArgumentException("The source is required.", nameof(request));
        }

        var now = _time.GetUtcNow();
        var owner = $"{tenantId}\u001f{ownerUserId}";
        await ReserveQuotaAsync(tenantId, ownerUserId, owner, request.SizeBytes, now, cancellationToken).ConfigureAwait(false);
        try
        {
            return await StoreAsync(tenantId, ownerUserId, request, content, now, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseQuota(owner, request.SizeBytes);
        }
    }

    private async Task<UserMediaRecord> StoreAsync(
        string tenantId,
        string ownerUserId,
        UserMediaPutRequest request,
        Stream content,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var retention = request.Retention ?? _options.RetentionFor(tenantId);
        retention = retention < TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : retention > TimeSpan.FromDays(30) ? TimeSpan.FromDays(30) : retention;

        var storage = await _resolver.ResolveAsync(StorageUsages.UserMedia, tenantId, cancellationToken).ConfigureAwait(false);
        var mediaId = UserMediaKey.NewMediaId();
        var key = UserMediaKey.For(tenantId, ownerUserId, mediaId);

        string sha256;
        try
        {
            await using var counting = new HashingCountingStream(content, request.SizeBytes);
            await storage.PutAsync(counting, key, request.ContentType, request.SizeBytes, null, cancellationToken).ConfigureAwait(false);
            if (counting.Count != request.SizeBytes)
            {
                throw new InvalidDataException("The content is shorter than the declared size.");
            }

            sha256 = counting.HexHash();
        }
        catch
        {
            await TryDeleteObjectAsync(storage, key).ConfigureAwait(false);
            throw;
        }

        var record = new UserMediaRecord(
            mediaId, tenantId, ownerUserId, key, request.ContentType, request.SizeBytes, sha256, request.Source.Trim(),
            now, now + retention, UserMediaState.Available, request.SessionId, request.CorrelationId, request.Width, request.Height);
        UserMediaQuotaInsert outcome;
        try
        {
            outcome = await _records.InsertWithinQuotaAsync(record, _options.MaxItemsPerUser, _options.MaxBytesPerUser, now, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await TryDeleteObjectAsync(storage, key).ConfigureAwait(false);
            throw;
        }

        if (!outcome.Inserted)
        {
            // Another upload, possibly on another replica, used the room between the early check and this insert.
            await TryDeleteObjectAsync(storage, key).ConfigureAwait(false);
            throw outcome.ExceededLimit == "items"
                ? new UserMediaQuotaExceededException(
                    $"The limit of {_options.MaxItemsPerUser} stored media items per user is reached.", "items", _options.MaxItemsPerUser, outcome.CurrentItems)
                : new UserMediaQuotaExceededException(
                    $"The limit of {_options.MaxBytesPerUser} stored bytes per user would be exceeded.", "bytes", _options.MaxBytesPerUser, outcome.CurrentBytes);
        }

        return record;
    }

    private async Task ReserveQuotaAsync(
        string tenantId, string ownerUserId, string owner, long sizeBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var gate = _quotaGates[(owner.GetHashCode() & int.MaxValue) % _quotaGates.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var usage = await _records.GetUsageAsync(tenantId, ownerUserId, now, cancellationToken).ConfigureAwait(false);
            (int Items, long Bytes) inFlight;
            lock (_reserved)
            {
                inFlight = _reserved.GetValueOrDefault(owner);
            }

            if (usage.Items + inFlight.Items + 1 > _options.MaxItemsPerUser)
            {
                throw new UserMediaQuotaExceededException(
                    $"The limit of {_options.MaxItemsPerUser} stored media items per user is reached.", "items", _options.MaxItemsPerUser, usage.Items + inFlight.Items);
            }

            if (usage.Bytes + inFlight.Bytes + sizeBytes > _options.MaxBytesPerUser)
            {
                throw new UserMediaQuotaExceededException(
                    $"The limit of {_options.MaxBytesPerUser} stored bytes per user would be exceeded.", "bytes", _options.MaxBytesPerUser, usage.Bytes + inFlight.Bytes);
            }

            lock (_reserved)
            {
                _reserved[owner] = (inFlight.Items + 1, inFlight.Bytes + sizeBytes);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void ReleaseQuota(string owner, long sizeBytes)
    {
        lock (_reserved)
        {
            var current = _reserved.GetValueOrDefault(owner);
            if (current.Items <= 1)
            {
                _reserved.Remove(owner);
            }
            else
            {
                _reserved[owner] = (current.Items - 1, current.Bytes - sizeBytes);
            }
        }
    }

    /// <inheritdoc />
    public async Task<UserMediaRecord?> GetRecordAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        var record = await FindAsync(tenantId, ownerUserId, mediaId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : Effective(record, _time.GetUtcNow());
    }

    /// <inheritdoc />
    public async Task<UserMediaReadResult> OpenReadAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        UserMediaByteRange? range,
        CancellationToken cancellationToken = default)
    {
        var stored = await FindAsync(tenantId, ownerUserId, mediaId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return UserMediaReadResult.Failed(UserMediaReadStatus.NotFound);
        }

        var record = Effective(stored, _time.GetUtcNow());
        if (record.State == UserMediaState.Expired)
        {
            return UserMediaReadResult.Failed(UserMediaReadStatus.Expired, record);
        }

        if (record.State == UserMediaState.Deleted)
        {
            return UserMediaReadResult.Failed(UserMediaReadStatus.Deleted, record);
        }

        long start = 0, length = record.SizeBytes;
        var partial = false;
        if (range is { } requested)
        {
            if (!TryResolveRange(requested, record.SizeBytes, out start, out length))
            {
                return UserMediaReadResult.Failed(UserMediaReadStatus.RangeNotSatisfiable, record);
            }

            partial = start != 0 || length != record.SizeBytes;
        }

        var storage = await _resolver.ResolveAsync(StorageUsages.UserMedia, tenantId, cancellationToken).ConfigureAwait(false);
        var stream = await storage.OpenReadAsync(record.StorageKey, start, length > 0 ? length : null, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return UserMediaReadResult.Failed(UserMediaReadStatus.NotFound);
        }

        return UserMediaReadResult.Opened(record, stream, start, length, partial);
    }

    /// <inheritdoc />
    public async Task<UserMediaAccessGrant?> CreateAccessAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        UserMediaDisposition disposition,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        var stored = await FindAsync(tenantId, ownerUserId, mediaId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var record = Effective(stored, now);
        if (record.State != UserMediaState.Available)
        {
            return null;
        }

        ttl = ttl < MinAccessTtl ? MinAccessTtl : ttl > MaxAccessTtl ? MaxAccessTtl : ttl;
        var expiresAt = now + ttl;
        if (expiresAt > record.ExpiresAt)
        {
            expiresAt = record.ExpiresAt;
            ttl = expiresAt - now;
        }

        if (_options.AccessMode == UserMediaAccessPreference.Auto
            && (disposition == UserMediaDisposition.Inline || _tokens is null))
        {
            var storage = await _resolver.ResolveAsync(StorageUsages.UserMedia, tenantId, cancellationToken).ConfigureAwait(false);
            var url = await storage.TryGetPublicUrlAsync(record.StorageKey, ttl, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(url))
            {
                return new UserMediaAccessGrant(UserMediaAccessMode.SignedUrl, url, null, expiresAt);
            }
        }

        if (_tokens is null)
        {
            throw new InvalidOperationException(
                "The storage provider cannot sign a URL and no IUserMediaTokenProtector is registered, so no access can be issued.");
        }

        var token = _tokens.Protect(new UserMediaTokenPayload(tenantId, ownerUserId, record.MediaId, disposition, expiresAt));
        return new UserMediaAccessGrant(UserMediaAccessMode.HostToken, null, token, expiresAt);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        var record = await FindAsync(tenantId, ownerUserId, mediaId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.State != UserMediaState.Available)
        {
            return false;
        }

        var storage = await _resolver.ResolveAsync(StorageUsages.UserMedia, tenantId, cancellationToken).ConfigureAwait(false);
        await storage.DeleteAsync(record.StorageKey, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        await _records.ReplaceAsync(
            record with { State = UserMediaState.Deleted, ExpiresAt = record.ExpiresAt < now ? record.ExpiresAt : now },
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> DeleteAllForUserAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        var records = await _records.ListByOwnerAsync(tenantId, ownerUserId, cancellationToken).ConfigureAwait(false);
        var deleted = 0;
        foreach (var record in records.Where(record => record.State == UserMediaState.Available))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await DeleteAsync(tenantId, ownerUserId, record.MediaId, cancellationToken).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserMediaRecord>> ListAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        var now = _time.GetUtcNow();
        var list = await _records.ListByOwnerAsync(tenantId, ownerUserId, cancellationToken).ConfigureAwait(false);
        return list.Select(record => Effective(record, now)).ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId, string ownerUserId, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        var now = _time.GetUtcNow();
        var list = await _records.ListByCorrelationAsync(tenantId, ownerUserId, correlationId, cancellationToken).ConfigureAwait(false);
        return list.Select(record => Effective(record, now)).ToArray();
    }

    /// <inheritdoc />
    public async Task<UserMediaExpiryResult> ExpireDueAsync(DateTimeOffset now, int batch, CancellationToken cancellationToken = default)
    {
        if (batch < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(batch), "The batch size must be at least 1.");
        }

        int expired = 0, failed = 0, purged = 0;
        UserMediaDueCursor? cursor = null;
        while (true)
        {
            var page = await _records.ListDueAsync(now, batch, cursor, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var record in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var storage = await _resolver.ResolveAsync(StorageUsages.UserMedia, record.TenantId, cancellationToken).ConfigureAwait(false);
                    await storage.DeleteAsync(record.StorageKey, cancellationToken).ConfigureAwait(false);
                    // The record was read before the object was removed: a delete that landed since must stay Deleted.
                    if (await _records.ReplaceIfStateAsync(record with { State = UserMediaState.Expired }, UserMediaState.Available, cancellationToken).ConfigureAwait(false))
                    {
                        expired++;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failed++;
                    _logger?.LogWarning(exception, "A user media object could not be expired; it is tried again at the next pass.");
                }
            }

            var last = page[^1];
            cursor = new UserMediaDueCursor(last.ExpiresAt, last.MediaId);
            if (page.Count < batch)
            {
                break;
            }
        }

        var cutoff = now - _options.TombstoneRetention;
        while (true)
        {
            var old = await _records.ListTombstonesAsync(cutoff, batch, cancellationToken).ConfigureAwait(false);
            var removed = 0;
            foreach (var record in old)
            {
                if (await _records.RemoveAsync(record.TenantId, record.OwnerUserId, record.MediaId, cancellationToken).ConfigureAwait(false))
                {
                    removed++;
                }
            }

            purged += removed;
            if (removed == 0 || old.Count < batch)
            {
                break;
            }
        }

        return new UserMediaExpiryResult(expired, failed, purged);
    }

    private async Task<UserMediaRecord?> FindAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(ownerUserId) || string.IsNullOrWhiteSpace(mediaId))
        {
            return null;
        }

        return await _records.GetAsync(tenantId, ownerUserId, mediaId, cancellationToken).ConfigureAwait(false);
    }

    private static UserMediaRecord Effective(UserMediaRecord record, DateTimeOffset now)
        => record.State == UserMediaState.Available && record.ExpiresAt <= now ? record with { State = UserMediaState.Expired } : record;

    private static bool TryResolveRange(UserMediaByteRange range, long size, out long start, out long length)
    {
        start = 0;
        length = 0;
        if (range.From is null)
        {
            // suffix: the last N bytes
            if (range.To is not { } suffix || suffix < 1)
            {
                return false;
            }

            length = Math.Min(suffix, size);
            start = size - length;
            return true;
        }

        if (range.From < 0 || range.From >= size || (range.To is { } to && to < range.From))
        {
            return false;
        }

        start = range.From.Value;
        var last = Math.Min(range.To ?? size - 1, size - 1);
        length = last - start + 1;
        return true;
    }

    private async Task TryDeleteObjectAsync(IObjectStorage storage, string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "A user media object could not be removed after a failed put.");
        }
    }
}
