using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Storage.Tests.Support;

public sealed class FakeModuleRegistry(params ModuleDescriptor[] descriptors) : IModuleRegistry
{
    private readonly List<ModuleDescriptor> _descriptors = [.. descriptors];

    public IReadOnlyList<ModuleDescriptor> ListRegistered() => _descriptors;
}

public sealed class FakeModuleEnablementStore : IModuleEnablementStore
{
    private readonly Dictionary<(string TenantId, string ModuleName), ModuleEnablementRecord> _records = [];

    public void Set(ModuleEnablementRecord record) => _records[(record.TenantId, record.ModuleName)] = record;

    public ValueTask<ModuleEnablementRecord> GetAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
        => _records.TryGetValue((tenantId, moduleName), out var record)
            ? ValueTask.FromResult(record)
            : ValueTask.FromResult(ModuleEnablementRecord.CreateDefault(tenantId, moduleName));

    public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ModuleEnablementRecord>>(
            _records.Values.Where(r => r.TenantId == tenantId).ToArray());

    public ValueTask UpsertAsync(
        ModuleEnablementRecord record,
        CancellationToken cancellationToken = default)
    {
        Set(record);
        return ValueTask.CompletedTask;
    }
}

public static class TestLayout
{
    /// <summary>Layout options read from in-memory configuration (none = defaults: no base path, tenant prefix auto).</summary>
    public static Lari.AI.Storage.Configuration.StorageLayoutOptions Options(params (string Key, string Value)[] settings)
        => Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
                .Build());
}

public sealed class InMemoryObjectStorage(string providerName) : IObjectStorage
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StoredObject> _objects = new(StringComparer.Ordinal);

    public string ProviderName { get; } = providerName;

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        _objects[obj.Key] = obj;
        return Task.FromResult(obj.Key);
    }

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.TryGetValue(key, out var obj) ? obj : null);

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.TryRemove(key, out _));

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.ContainsKey(key));

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        IEnumerable<string> keys = _objects.Keys;
        if (prefix is not null)
        {
            keys = keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal));
        }

        return Task.FromResult<IReadOnlyCollection<string>>(keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }
}
