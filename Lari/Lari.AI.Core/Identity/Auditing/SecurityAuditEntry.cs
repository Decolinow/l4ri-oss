namespace Lari.AI.Core.Identity.Auditing;

/// <summary>
/// One security audit event. API contract: <c>UserId</c> is null when no account is behind the event (an unknown login, a system
/// action); <c>Identifier</c> is never null (an empty string when unknown) and is what the event is about (a login name, a call id,
/// a tenant), so clients must not print it unchecked.
/// </summary>
public sealed record SecurityAuditEntry(
    Guid Id,
    string TenantId,
    string? UserId,
    string Identifier,
    SecurityAuditAction Action,
    string Detail,
    DateTimeOffset Timestamp)
{
    /// <summary>
    /// Display name of <c>UserId</c> when the event was recorded, so the event still says who did it after the account is gone or to
    /// a reader who may not list users. Null on events recorded before names were kept, on events with no account behind them, and
    /// after the person's data is erased. The first-party stores fill it.
    /// </summary>
    public string? ActorName { get; init; }

    /// <summary>Address the request came from; null when unknown or when the event records no origin.</summary>
    public string? SourceIp { get; init; }

    /// <summary>User agent the client sent, at most 256 characters; null when unknown.</summary>
    public string? UserAgent { get; init; }
}
