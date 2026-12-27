namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// A user of a tenant as the API shows them. <see cref="Roles"/> and <see cref="Permissions"/> are the <b>effective</b> values (derived from the
/// access profiles the user holds), read-only: the account record persists them empty and no code reads that copy for authorization.
/// </summary>
public sealed record UserAccessProfile(
    string UserId,
    string TenantId,
    string Email,
    string DisplayName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The user name used to sign in. Empty when the user has none.</summary>
    public string UserName { get; init; } = string.Empty;

    /// <summary>
    /// Ids of the access profiles the user holds in the tenant (effective value filled in by the resolver; the copy persisted on the
    /// account is empty and never read for authorization).
    /// </summary>
    public IReadOnlyList<string> ProfileIds { get; init; } = [];

    /// <summary>The same profiles with their names (<c>{ id, name, builtIn }</c>), for screens; effective, read-only.</summary>
    public IReadOnlyList<AccessProfileReference> Profiles { get; init; } = [];
    /// <summary>
    /// Names of the providers the user can sign in with (for example password or an external provider). Empty by default.
    /// </summary>
    public IReadOnlyList<string> AuthenticationProviders { get; init; } = [];

    /// <summary>
    /// True for an account a service signs in with instead of a person, as the host operator lists in
    /// <c>Authentication:ServiceAccountUserIds</c>. Filled in when the API describes the user; the stored value is never read. It changes
    /// nothing the account may do.
    /// </summary>
    public bool IsServiceAccount { get; init; }

    /// <summary>Whether the account has a second factor. Filled in when the API describes the signed-in user; the stored value is never read.</summary>
    public bool MfaEnabled { get; init; }

    /// <summary>
    /// Whether the host requires a second factor of this account. With <see cref="MfaEnabled"/> false the session only reaches the
    /// account routes until the user enrolls. Filled in when the API describes the signed-in user; the stored value is never read.
    /// </summary>
    public bool MfaRequired { get; init; }

    /// <summary>
    /// The version of the user's access in the tenant (see the user update route): filled in when the API describes the user, never stored
    /// with the account. Send it back as <c>version</c> to refuse a change when someone else changed the access in between.
    /// </summary>
    public long? Version { get; init; }

    /// <summary>
    /// Effective tenant presentation values (BCP-47 locale, ISO 4217 currency,
    /// IANA time zone). The API fills them in when it returns the profile to a
    /// signed-in client; they are not part of the stored account.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>Effective ISO 4217 currency code of the tenant; <c>null</c> when it has none.</summary>
    public string? Currency { get; init; }

    /// <summary>Effective IANA time zone id of the tenant.</summary>
    public string? TimeZone { get; init; }
}
