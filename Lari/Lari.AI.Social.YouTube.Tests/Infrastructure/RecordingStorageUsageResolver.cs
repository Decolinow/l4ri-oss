using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

/// <summary>
/// <see cref="IStorageUsageResolver"/> test double: returns the storage registered for a tenant, throws for any other
/// tenant, and records every <c>(usage, tenantId)</c> it was asked for.
/// </summary>
public sealed class RecordingStorageUsageResolver(params (string TenantId, IObjectStorage Storage)[] storages) : IStorageUsageResolver
{
    private readonly Dictionary<string, IObjectStorage> _storages = storages.ToDictionary(entry => entry.TenantId, entry => entry.Storage);

    public List<(string Usage, string TenantId)> Requests { get; } = [];

    public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
    {
        Requests.Add((usage, tenantId));
        return _storages.TryGetValue(tenantId, out var storage)
            ? Task.FromResult(storage)
            : Task.FromException<IObjectStorage>(new InvalidOperationException($"No storage is configured for tenant '{tenantId}'."));
    }
}
