using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// Stores the display preferences of a user per tenant, so they follow the user across browsers and devices. The document is
/// replaced as a whole (last write wins). Tenant and user ids are trimmed and compared case-insensitively.
/// </summary>
public interface IUserPreferencesStore
{
    /// <summary>The stored document, or null when the user has never saved one in this tenant.</summary>
    ValueTask<UserPreferences?> GetAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the document of the user in the tenant and returns what was stored.</summary>
    ValueTask<UserPreferences> UpsertAsync(
        UserPreferences preferences,
        CancellationToken cancellationToken = default);
}
