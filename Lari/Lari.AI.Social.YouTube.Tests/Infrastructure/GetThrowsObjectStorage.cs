using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

/// <summary>
/// Storage whose whole-object read throws: a caller that needs only the type, the size and a stream must use
/// <c>GetInfoAsync</c> and <c>OpenReadAsync</c>.
/// </summary>
public sealed class GetThrowsObjectStorage : IObjectStorage
{
    private readonly Dictionary<string, (byte[] Content, string ContentType)> _objects = [];

    public string ProviderName => "get-throws";

    public void Add(string key, byte[] content, string contentType) => _objects[key] = (content, contentType);

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("The whole object must not be loaded.");

    public Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.TryGetValue(key, out var o)
            ? new StoredObjectInfo(key, o.ContentType, o.Content.LongLength)
            : null);

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult<Stream?>(_objects.TryGetValue(key, out var o) ? new MemoryStream(o.Content) : null);

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.ContainsKey(key));

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
