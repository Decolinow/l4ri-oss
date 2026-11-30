using Lari.AI.Core.Identity.Configuration;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the installation-wide system settings.</summary>
public interface IGlobalSystemSettingsStore
{
    /// <summary>Returns the settings.</summary>
    ValueTask<GlobalSystemSettings> GetAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the settings. The write is refused when the stored version is not <paramref name="expectedVersion"/>.
    /// </summary>
    ValueTask UpsertAsync(
        GlobalSystemSettings settings,
        long expectedVersion,
        CancellationToken cancellationToken = default);
}
