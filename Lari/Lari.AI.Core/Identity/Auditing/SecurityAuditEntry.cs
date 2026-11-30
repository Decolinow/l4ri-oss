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
    DateTimeOffset Timestamp);
