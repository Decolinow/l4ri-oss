namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// Catalog entry for a tenant. The catalog is global; tenant-owned settings and
/// business data remain partitioned by <see cref="Id"/>.
/// </summary>
public sealed record Tenant(
    string Id,
    string DisplayName,
    TenantStatus Status,
    bool IsFirst,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
