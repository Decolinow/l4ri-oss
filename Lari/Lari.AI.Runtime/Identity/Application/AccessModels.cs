using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>A refusal of an access operation: the HTTP status, a stable machine code, a message for a person, and optional structured details.</summary>
public sealed record AccessFailure(int Status, string Code, string Message, object? Details = null);

/// <summary>Result of an access operation: a value or a <see cref="AccessFailure"/>.</summary>
public readonly record struct AccessResult<T>(T? Value, AccessFailure? Failure)
{
    /// <summary>Whether the operation succeeded.</summary>
    public bool Succeeded => Failure is null;

    /// <summary>Creates a successful result.</summary>
    public static AccessResult<T> Ok(T value) => new(value, null);

    /// <summary>Creates a failed result with an HTTP status, a stable code and a message.</summary>
    public static AccessResult<T> Fail(int status, string code, string message, object? details = null)
        => new(default, new AccessFailure(status, code, message, details));

    /// <summary>Creates a failed result from the failure.</summary>
    public static AccessResult<T> Fail(AccessFailure failure) => new(default, failure);
}

/// <summary>The body of create, update and clone: <c>version</c> is required by update only.</summary>
public sealed record AccessProfileInput(string? Name, string? Description, IReadOnlyList<string>? Permissions, long? Version = null);

/// <summary>A profile with the number of users holding it (built-in profiles included).</summary>
public sealed record AccessProfileView(AccessProfile Profile, int UserCount);

/// <summary>A profile created by a clone, with the permissions of the source that the caller could not copy.</summary>
public sealed record AccessProfileCloneResult(AccessProfile Profile, IReadOnlyList<string> DroppedPermissions);

/// <summary>
/// A user that holds a profile.
/// </summary>
/// <param name="UserId">Identifier of the user.</param>
/// <param name="DisplayName">Name shown for the user.</param>
/// <param name="Email">Email address of the user.</param>
/// <param name="IsActive">Whether the account is active.</param>
public sealed record AccessProfileUsageUser(string UserId, string DisplayName, string Email, bool IsActive);

/// <summary>
/// An agent that references a profile.
/// </summary>
/// <param name="Id">Identifier of the agent.</param>
/// <param name="Name">Name of the agent.</param>
public sealed record AccessProfileUsageAgent(Guid Id, string Name);

/// <summary>Who and what references a profile: the first 50 users and agents, the totals, and whether it is a registration default.</summary>
public sealed record AccessProfileUsage(
    IReadOnlyList<AccessProfileUsageUser> Users,
    int UserCount,
    IReadOnlyList<AccessProfileUsageAgent> Agents,
    int AgentCount,
    bool RegistrationDefault);

/// <summary>
/// A change to what a user holds in a tenant. <see cref="Account"/> is the account row to store in <see cref="TenantId"/> (the existing
/// one, or the user's account of another tenant when the host administrator grants access to a tenant the user was not in).
/// <see cref="HostPermissions"/> null keeps the host-level grants of the current membership.
/// </summary>
public sealed record UserAccessChange(
    AccessCaller Caller,
    string TenantId,
    UserAccessAccount Account,
    bool IsActive,
    IReadOnlyList<string> ProfileIds,
    IReadOnlyList<string>? HostPermissions = null,
    bool SelfProtected = true,
    long? ExpectedVersion = null);

/// <summary>
/// The version of what a user holds in a tenant, as <c>GET api/admin/users</c> returns it and <c>PUT api/admin/users/{id}</c> accepts it
/// back: the membership's last update in Unix milliseconds (0 for a user without a membership). A change that names a version other than
/// the current one is refused with <c>409 version_conflict</c>.
/// </summary>
public static class UserAccessVersion
{
    /// <summary>
    /// The version of the user's membership: its last update in Unix milliseconds, 0 without a membership.
    /// </summary>
    public static long Of(TenantMembership? membership)
        => membership is null ? 0 : membership.UpdatedAt.ToUnixTimeMilliseconds();
}

/// <summary>The stored membership and account after an applied <see cref="UserAccessChange"/>, with what changed (for the audit entry).</summary>
public sealed record UserAccessChangeResult(
    UserAccessAccount Account,
    TenantMembership Membership,
    bool WasActive,
    IReadOnlyList<string> AddedProfileIds,
    IReadOnlyList<string> RemovedProfileIds);
