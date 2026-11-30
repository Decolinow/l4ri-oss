namespace Lari.AI.Core.Status.Domain;

/// <summary>What a status contributor is asked about: the tenant of the caller (for a tenant-scope contributor), the time and the thresholds.</summary>
public sealed record StatusContext(string TenantId, DateTimeOffset Now, StatusThresholds Thresholds);
