using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Configuration;

/// <summary>
/// The tenant-level system settings: sign-in options, the default agent and presentation.
/// </summary>
/// <param name="TenantId">The tenant the settings belong to.</param>
/// <param name="SelfRegistrationEnabled">Whether people can create their own account.</param>
/// <param name="PasswordRegistrationEnabled">Whether self-registration with a password is allowed.</param>
/// <param name="GoogleAuthenticationEnabled">Whether signing in with Google is enabled.</param>
/// <param name="GitHubAuthenticationEnabled">Whether signing in with GitHub is enabled.</param>
/// <param name="DefaultAgentId">The agent a new conversation starts with; <c>null</c> for none.</param>
/// <param name="UpdatedAt">When the settings were last changed.</param>
/// <param name="UpdatedBy">Who changed them last.</param>
public sealed record LariSystemSettings(
    string TenantId,
    bool SelfRegistrationEnabled,
    bool PasswordRegistrationEnabled,
    bool GoogleAuthenticationEnabled,
    bool GitHubAuthenticationEnabled,
    Guid? DefaultAgentId,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    /// <summary>
    /// Context assembly controls are kept on the tenant settings record so a
    /// tenant can tune prompt metadata without changing host-wide tool policy.
    /// </summary>
    public DefaultAgentContextSettings DefaultAgentContext { get; init; } = new();

    /// <summary>
    /// Ids of the access profiles a self-registered or externally signed-in user receives (default <c>["viewer"]</c>). Never
    /// <c>administrator</c>, and every id must resolve in the tenant. Settings documents written before this field existed read back with the default.
    /// </summary>
    public IReadOnlyList<string> DefaultProfileIds
    {
        get => field is { Count: > 0 } ? field : [BuiltInAccessProfiles.ViewerId];
        init;
    }

    /// <summary>
    /// Locale, currency and time zone the tenant presents numbers, money and
    /// dates in. Settings documents written before this field existed read
    /// back with the defaults, also for adapters that materialise records
    /// without running property initializers.
    /// </summary>
    public TenantPresentationSettings Presentation
    {
        get => field ?? new();
        init;
    }

    /// <summary>
    /// How images attached to a chat message reach the agent, and which vision model describes them. Settings documents written before
    /// this field existed read back with the defaults (<see cref="ImageInputMode.Native"/>).
    /// </summary>
    public TenantImageInputSettings ImageInput
    {
        get => field ?? new();
        init;
    }

    /// <summary>The run limits of the organization's agents; empty values keep the host's.</summary>
    public TenantRunLimits RunLimits
    {
        get => field ?? new();
        init;
    }

    /// <summary>
    /// The defaults of a new tenant: self-registration off (password registration stays allowed once it is turned on), external providers off, no default agent, updated by <c>system</c>.
    /// </summary>
    public static LariSystemSettings CreateDefault(string tenantId)
        => new(
            tenantId,
            SelfRegistrationEnabled: false,
            PasswordRegistrationEnabled: true,
            GoogleAuthenticationEnabled: false,
            GitHubAuthenticationEnabled: false,
            DefaultAgentId: null,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "system");
}
