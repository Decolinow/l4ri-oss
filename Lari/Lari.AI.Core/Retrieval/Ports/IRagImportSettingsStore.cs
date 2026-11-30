using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Tenant-scoped store for <see cref="RagImportSettings"/>. Unset settings
/// resolve to <see cref="RagImportSettings.CreateDefault"/>.
/// </summary>
public interface IRagImportSettingsStore
{
    /// <summary>Returns the import settings of the tenant, or the defaults when none are stored.</summary>
    ValueTask<RagImportSettings> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Stores the settings of the tenant.</summary>
    ValueTask UpsertAsync(
        RagImportSettings settings,
        CancellationToken cancellationToken = default);
}
