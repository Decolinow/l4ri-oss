using System.Collections.Concurrent;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>Process-local <see cref="IRagSourceSettingsStore"/>.</summary>
public sealed class InMemoryRagSourceSettingsStore : IRagSourceSettingsStore
{
    private readonly ConcurrentDictionary<string, bool> _allow = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Tenant, Guid Document), bool> _referenceOnly = new();

    /// <inheritdoc />
    public ValueTask<bool> GetAllowDownloadAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_allow.GetValueOrDefault(Key(tenantId)));

    /// <inheritdoc />
    public ValueTask SetAllowDownloadAsync(string tenantId, bool allowDownload, CancellationToken cancellationToken = default)
    {
        _allow[Key(tenantId)] = allowDownload;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlySet<Guid>> GetReferenceOnlyAsync(
        string tenantId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var tenant = Key(tenantId);
        IReadOnlySet<Guid> result = documentIds.Where(id => _referenceOnly.ContainsKey((tenant, id))).ToHashSet();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public ValueTask SetReferenceOnlyAsync(
        string tenantId,
        Guid documentId,
        bool referenceOnly,
        CancellationToken cancellationToken = default)
    {
        if (referenceOnly)
        {
            _referenceOnly[(Key(tenantId), documentId)] = true;
        }
        else
        {
            _referenceOnly.TryRemove((Key(tenantId), documentId), out _);
        }

        return ValueTask.CompletedTask;
    }

    private static string Key(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return tenantId.Trim().ToLowerInvariant();
    }
}
