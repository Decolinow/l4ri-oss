namespace Lari.AI.Core.ChannelSettings;

/// <summary>How the WhatsApp channel of a tenant works.</summary>
public enum WhatsAppMode
{
    /// <summary>Not in use.</summary>
    Off,

    /// <summary>Against the local simulator; nothing is sent to Meta.</summary>
    Simulator,

    /// <summary>Against the Meta Cloud API.</summary>
    Meta
}

/// <summary>
/// The WhatsApp configuration of one tenant. Secrets are named by their key in the tenant's secret store, never held here.
/// </summary>
public sealed record WhatsAppTenantSettings
{
    /// <summary>Owning tenant; one configuration per tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>Off, simulator or Meta.</summary>
    public WhatsAppMode Mode { get; init; }

    /// <summary>Business phone number id; at most one tenant holds each.</summary>
    public string? PhoneNumberId { get; init; }

    /// <summary>WhatsApp Business Account id.</summary>
    public string? WabaId { get; init; }

    /// <summary>Graph API version, for example <c>v27.0</c>; null keeps the host's.</summary>
    public string? GraphApiVersion { get; init; }

    /// <summary>Agent that answers inbound conversations.</summary>
    public Guid? RouterAgentId { get; init; }

    /// <summary>
    /// Who this number answers: <c>team</c> (linked numbers only) or <c>public</c> (anyone who writes); null keeps the host's.
    /// </summary>
    public string? Audience { get; init; }

    /// <summary>Secret key holding the Graph API access token.</summary>
    public string? AccessTokenSecretKey { get; init; }

    /// <summary>Secret key holding the Meta app secret.</summary>
    public string? AppSecretSecretKey { get; init; }

    /// <summary>Secret key holding the webhook verify token.</summary>
    public string? VerifyTokenSecretKey { get; init; }

    /// <summary>When it was last saved; null when it comes from the host configuration.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Who last saved it.</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>Keeps the WhatsApp configuration of each tenant.</summary>
public interface IWhatsAppSettingsStore
{
    /// <summary>The saved configuration of the tenant, or null.</summary>
    ValueTask<WhatsAppTenantSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>The configuration that holds the phone number id, or null.</summary>
    ValueTask<WhatsAppTenantSettings?> FindByPhoneNumberIdAsync(string phoneNumberId, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the tenant's configuration; false when another tenant holds the phone number id.</summary>
    ValueTask<bool> TrySaveAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>The configuration in force for a tenant.</summary>
/// <param name="Settings">The saved configuration, or the one derived from the host configuration.</param>
/// <param name="FromHost">True when nothing was saved and the values come from <c>Modules:whatsapp:*</c>.</param>
/// <param name="AccessTokenSet">An access token is available.</param>
/// <param name="AppSecretSet">An app secret is available.</param>
/// <param name="VerifyTokenSet">A verify token is available.</param>
public sealed record EffectiveWhatsAppSettings(
    WhatsAppTenantSettings Settings, bool FromHost, bool AccessTokenSet, bool AppSecretSet, bool VerifyTokenSet);

/// <summary>Outcome of reading the phone number at the Graph API. Never carries a credential.</summary>
public sealed record WhatsAppConnectionResult(
    bool Ok, string Message, string? DisplayName = null, string? NameStatus = null, string? QualityRating = null);

/// <summary>What the administration API needs from the WhatsApp channel; registered by <c>AddWhatsApp</c>.</summary>
public interface IWhatsAppSettingsService
{
    /// <summary>The configuration in force for the tenant.</summary>
    ValueTask<EffectiveWhatsAppSettings> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>What <paramref name="settings"/> would be in force as, without saving.</summary>
    ValueTask<EffectiveWhatsAppSettings> DescribeAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Saves; false when the phone number id belongs to another tenant.</summary>
    ValueTask<bool> TrySaveAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Reads the phone number at the Graph API; no message is sent.</summary>
    Task<WhatsAppConnectionResult> TestConnectionAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default);
}
