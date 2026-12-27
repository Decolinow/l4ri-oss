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

    /// <summary>How the caller signed in; <see cref="AuthMethodPersonalToken"/> for a personal access token. A principal from a session has no such claim.</summary>
    public const string AuthMethod = "lari:auth_method";

    /// <summary>The <see cref="AuthMethod"/> value of a request authenticated by a personal access token.</summary>
    public const string AuthMethodPersonalToken = "personal_token";

    /// <summary>The id of the personal access token that authenticated the request.</summary>
    public const string TokenId = "lari:token_id";

    /// <summary>Present on a session whose account must still enroll a second factor; only the account routes accept it.</summary>
    public const string MfaEnrollmentRequired = "lari:mfa_enrollment_required";
}
