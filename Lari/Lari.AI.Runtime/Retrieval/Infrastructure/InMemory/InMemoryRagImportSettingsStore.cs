using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>An import settings store that keeps settings in memory, for a single process.</summary>
public sealed class InMemoryRagImportSettingsStore : IRagImportSettingsStore
{
    private readonly ConcurrentDictionary<string, RagImportSettings> _settings =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<RagImportSettings> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var normalizedTenant = NormalizeTenant(tenantId);
        return ValueTask.FromResult(
            _settings.GetOrAdd(
                normalizedTenant,
                _ => RagImportSettings.CreateDefault(normalizedTenant)));
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        RagImportSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.TenantId);
        _settings[NormalizeTenant(settings.TenantId)] = settings;
        return ValueTask.CompletedTask;
    }

    private static string NormalizeTenant(string tenantId)
        => tenantId.Trim().ToLowerInvariant();
}
