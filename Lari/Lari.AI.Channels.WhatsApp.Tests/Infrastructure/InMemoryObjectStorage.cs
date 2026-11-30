using System.Collections.Concurrent;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

/// <summary>
/// In-memory <see cref="IObjectStorage"/> implementation for testing.
/// </summary>
public sealed class InMemoryObjectStorage : IObjectStorage
{
    private readonly ConcurrentDictionary<string, StoredObject> _objects = new();

    public string ProviderName => "in-memory";

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        _objects[obj.Key] = obj;
        return Task.FromResult(obj.Key);
    }

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        _objects.TryGetValue(key, out var obj);
        return Task.FromResult(obj);
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_objects.TryRemove(key, out _));
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_objects.ContainsKey(key));
    }

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var query = _objects.Keys.AsEnumerable();
        if (!string.IsNullOrEmpty(prefix))
        {
            query = query.Where(key => key.StartsWith(prefix, StringComparison.Ordinal));
        }

        return Task.FromResult<IReadOnlyCollection<string>>(query.ToList());
    }

    public IReadOnlyCollection<StoredObject> All => _objects.Values.ToList();
}
