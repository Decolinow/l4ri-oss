namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// Claim names shared by the host and independently packaged module APIs.
/// </summary>
public static class LariClaimTypes
{
    /// <summary>Claim carrying the tenant id.</summary>
    public const string TenantId = "lari:tenant_id";
    /// <summary>Claim carrying one permission id; a principal has one per permission held.</summary>
    public const string Permission = "lari:permission";

    /// <summary>One claim per access profile the user holds (built-in and custom ids); <c>AgentAccessPolicy</c> matches <c>RequiredProfiles</c> against it.</summary>
    public const string Profile = "lari:profile";
}
