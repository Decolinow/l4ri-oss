using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.LiveSuites;

/// <summary>
/// A one-object, read-only storage for the live suites that publish media, shared by source. The object is either held in
/// memory (a tiny generated image or video, used by the dry run) or read from a local file the operator names; it is never
/// uploaded anywhere by the stub. <see cref="PublicUrl"/> is returned by <c>TryGetPublicUrlAsync</c> (null means "this storage
/// cannot produce one"). A file larger than <see cref="MaxFileBytes"/> is refused, so a wrong path cannot start a huge upload.
/// </summary>
internal sealed class LiveMediaStorage : IObjectStorage
{
    /// <summary>The largest local file the stub serves.</summary>
    public const long MaxFileBytes = 64L * 1024 * 1024;

    private readonly string _key;
    private readonly string _contentType;
    private readonly byte[]? _bytes;
    private readonly string? _path;

    private LiveMediaStorage(string key, string contentType, byte[]? bytes, string? path, string? publicUrl)
    {
        _key = key;
        _contentType = contentType;
        _bytes = bytes;
        _path = path;
        PublicUrl = publicUrl;
    }

    /// <summary>The public URL handed to the adapter, or null.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Number of streams opened for reading.</summary>
    public int OpenCount { get; private set; }

    public string ProviderName => "live-stub";

    /// <summary>The key to put in <c>PublishableContent.MediaStorageKeys</c>.</summary>
    public string Key => _key;

    public static LiveMediaStorage FromBytes(string key, string contentType, byte[] bytes, string? publicUrl = null)
        => new(key, contentType, bytes, null, publicUrl);

    /// <summary>Serves a local file; throws when it does not exist or is above <see cref="MaxFileBytes"/>.</summary>
    public static LiveMediaStorage FromFile(string key, string contentType, string path, string? publicUrl = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The media file named by the live suite variable does not exist.");
        if (info.Length > MaxFileBytes) throw new InvalidOperationException($"The media file is {info.Length} bytes; the live suite refuses more than {MaxFileBytes}.");
        return new(key, contentType, null, info.FullName, publicUrl);
    }

    /// <summary>A valid 1x1 PNG.</summary>
    public static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>A few bytes shaped like an MP4 header: enough for a fake upstream, not a playable video.</summary>
    public static byte[] TinyMp4() =>
        [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0x00, 0x00, 0x00, 0x00, 0x6D, 0x70, 0x34, 0x32, 0x00, 0x00, 0x00, 0x08];

    private long Size => _bytes?.LongLength ?? new FileInfo(_path!).Length;

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The live media storage is read-only.");

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult<StoredObject?>(key != _key ? null : new StoredObject(_key, _bytes ?? File.ReadAllBytes(_path!), _contentType, Size));

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(key == _key);

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyCollection<string>>([_key]);

    public Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult<StoredObjectInfo?>(key != _key ? null : new StoredObjectInfo(_key, _contentType, Size));

    Task<Stream?> IObjectStorage.OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        if (key != _key) return Task.FromResult<Stream?>(null);
        OpenCount++;
        Stream stream = _bytes is not null ? new MemoryStream(_bytes) : new FileStream(_path!, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
        => Task.FromResult(key == _key ? PublicUrl : null);
}

/// <summary>Resolves every usage and tenant to the one storage of the suite.</summary>
internal sealed class LiveStorageResolver(IObjectStorage storage) : IStorageUsageResolver
{
    public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
        => Task.FromResult(storage);
}
