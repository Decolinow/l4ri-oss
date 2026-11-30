namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Per-tenant preference for which storage provider a usage should resolve
/// to, overriding the host binding/default. Absence of a record for a
/// (tenant, usage) pair means "no override" — <c>StorageUsageResolver</c>
/// falls through to the host-configured precedence, never a silent default.
/// </summary>
public sealed record StoragePreferenceRecord(
    string TenantId,
    string Usage,
    string ProviderName,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);
