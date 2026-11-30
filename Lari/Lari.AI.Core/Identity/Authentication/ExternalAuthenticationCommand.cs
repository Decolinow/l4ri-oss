namespace Lari.AI.Core.Identity.Authentication;

/// <param name="ProfileIds">The access profiles a newly created account receives (the tenant's registration defaults). Ignored for an existing account.</param>
public sealed record ExternalAuthenticationCommand(
    string TenantId,
    string Provider,
    string Subject,
    string Email,
    string DisplayName,
    string? UserName,
    bool AllowRegistration,
    IReadOnlyList<string>? ProfileIds = null);
