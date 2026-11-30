using Lari.AI.Core.Identity.Configuration;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the tenant system settings.</summary>
public interface ISystemSettingsStore
{
    /// <summary>Returns the settings of the tenant.</summary>
    ValueTask<LariSystemSettings> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Stores the settings, replacing those of the same tenant.</summary>
    ValueTask UpsertAsync(
        LariSystemSettings settings,
        CancellationToken cancellationToken = default);
}
