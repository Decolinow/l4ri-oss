namespace Lari.AI.Core.Memory.Domain;

/// <summary>Identity of a stored memory that a backend reports as older than a retention cutoff.</summary>
public sealed record ExpiredMemoryRef(string TenantId, string UserId, string MemoryId);
