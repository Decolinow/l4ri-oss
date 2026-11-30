namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// A named set of permissions of one tenant (a custom role). The four built-in profiles (<see cref="BuiltInAccessProfiles"/>) are code,
/// not rows: they exist in every tenant, are returned with <see cref="BuiltIn"/> true and version 0, and are never written to a store.
/// A user's access is the union of the profiles they hold (<see cref="TenantMembership.ProfileIds"/>).
/// </summary>
/// <param name="Id">Opaque and immutable: <c>apf_</c> plus 26 base32 characters for a custom profile, the fixed lower-case role name for a built-in one.</param>
/// <param name="TenantId">Normalized (trimmed, lower case). Empty for a built-in profile, which belongs to every tenant.</param>
/// <param name="Name">2 to 60 characters, NFKC-normalized, unique per tenant by <see cref="NameKey"/>.</param>
/// <param name="NameKey">The comparison form of <see cref="Name"/> (see <see cref="AccessProfileRules.NameKey"/>); the unique index of the stores.</param>
/// <param name="Permissions">Sorted ordinally by id; no duplicates.</param>
/// <param name="Version">1 on create, incremented by every successful update; the optimistic concurrency token.</param>
public sealed record AccessProfile(
    string Id,
    string TenantId,
    string Name,
    string NameKey,
    string Description,
    IReadOnlyList<string> Permissions,
    bool BuiltIn,
    long Version,
    DateTimeOffset CreatedAt,
    string? CreatedBy,
    DateTimeOffset UpdatedAt,
    string? UpdatedBy);

/// <summary>Result of a write to an <see cref="Ports.IAccessProfileStore"/>.</summary>
public enum AccessProfileWriteStatus
{
    /// <summary>The profile was inserted (version 1).</summary>
    Created,

    /// <summary>The profile was replaced (version = expected + 1).</summary>
    Replaced,

    /// <summary>Another profile of the tenant already has this name key.</summary>
    NameTaken,

    /// <summary>A profile with this id already exists (create only).</summary>
    IdTaken,

    /// <summary>The stored version is not the expected one (replace only); <see cref="AccessProfileWriteResult.Profile"/> holds the stored profile.</summary>
    VersionConflict,

    /// <summary>No profile with this id in the tenant (replace only).</summary>
    NotFound
}

/// <summary>Outcome of <see cref="Ports.IAccessProfileStore.CreateAsync"/> and <see cref="Ports.IAccessProfileStore.ReplaceAsync"/>.</summary>
public readonly record struct AccessProfileWriteResult(AccessProfileWriteStatus Status, AccessProfile? Profile)
{
    /// <summary>True when the profile was created or replaced.</summary>
    public bool Succeeded => Status is AccessProfileWriteStatus.Created or AccessProfileWriteStatus.Replaced;
}
