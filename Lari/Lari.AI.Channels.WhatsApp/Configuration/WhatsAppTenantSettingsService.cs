using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>What serves one business number: the saved configuration of its tenant with the secrets read.</summary>
public sealed record WhatsAppAccount(
    string TenantId,
    WhatsAppMode Mode,
    string? PhoneNumberId,
    string? GraphApiVersion,
    string? AccessToken,
    string? AppSecret)
{
    /// <summary>Never prints the secrets.</summary>
    public override string ToString() => $"WhatsAppAccount {{ TenantId = {TenantId}, Mode = {Mode} }}";
}

/// <summary>
/// The configuration in force for each tenant: what was saved, else <c>Modules:whatsapp:*</c> for the host's tenant. Read on
/// every call, so a change applies to the next message.
/// </summary>
public sealed class WhatsAppTenantSettingsService(
    IWhatsAppSettingsStore store,
    IOptions<WhatsAppOptions> options,
    IHttpClientFactory httpClients,
    ISecretStore? secrets = null,
    ISecretEncryptionService? encryption = null) : IWhatsAppSettingsService
{
    /// <summary>Name of the HTTP client of the connection test.</summary>
    public const string HttpClientName = "whatsapp-connection-test";

    private readonly WhatsAppOptions _host = options.Value;

    /// <inheritdoc />
    public async ValueTask<EffectiveWhatsAppSettings> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (await store.GetAsync(tenantId, cancellationToken) is { } saved)
        {
            return await DescribeAsync(saved, cancellationToken);
        }

        var isHost = IsHostTenant(tenantId) && !string.IsNullOrWhiteSpace(_host.PhoneNumberId) && _host.Mode != WhatsAppMode.Off;
        var settings = new WhatsAppTenantSettings
        {
            TenantId = tenantId,
            Mode = isHost ? _host.Mode ?? WhatsAppMode.Meta : WhatsAppMode.Off,
            PhoneNumberId = isHost ? _host.PhoneNumberId : null,
            WabaId = isHost ? _host.WabaId : null,
            GraphApiVersion = isHost ? _host.GraphApiVersion : null,
            RouterAgentId = isHost ? _host.RouterAgentId : null
        };
        var described = await DescribeAsync(settings, cancellationToken);
        return described with { FromHost = isHost };
    }

    /// <inheritdoc />
    public async ValueTask<EffectiveWhatsAppSettings> DescribeAsync(
        WhatsAppTenantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new EffectiveWhatsAppSettings(
            settings,
            FromHost: false,
            await IsSetAsync(settings.TenantId, settings.AccessTokenSecretKey, _host.AccessToken, cancellationToken),
            await IsSetAsync(settings.TenantId, settings.AppSecretSecretKey, _host.AppSecret, cancellationToken),
            await IsSetAsync(settings.TenantId, settings.VerifyTokenSecretKey, _host.VerifyToken, cancellationToken));
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySaveAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // The number of the host configuration belongs to its tenant even before that tenant saves anything.
        if (!IsHostTenant(settings.TenantId) && !string.IsNullOrWhiteSpace(settings.PhoneNumberId)
            && string.Equals(settings.PhoneNumberId, _host.PhoneNumberId, StringComparison.Ordinal))
        {
            return false;
        }

        return await store.TrySaveAsync(settings, cancellationToken);
    }

    /// <summary>
    /// What serves <paramref name="phoneNumberId"/>: the saved configuration that holds it, else the host tenant's saved one when
    /// the number is the host's (or none is given) and it names no other. Null when nothing was saved: the host configuration applies.
    /// Secrets the saved configuration may not use are null, so nothing signed or sent with them is accepted.
    /// </summary>
    public async ValueTask<WhatsAppAccount?> FindSavedAccountAsync(string? phoneNumberId, CancellationToken cancellationToken = default)
    {
        var saved = string.IsNullOrWhiteSpace(phoneNumberId)
            ? null
            : await store.FindByPhoneNumberIdAsync(phoneNumberId, cancellationToken);
        if (saved is null
            && (string.IsNullOrWhiteSpace(phoneNumberId) || string.Equals(phoneNumberId, _host.PhoneNumberId, StringComparison.Ordinal))
            && await store.GetAsync(_host.TenantId, cancellationToken) is { } host
            && (string.IsNullOrWhiteSpace(host.PhoneNumberId) || string.IsNullOrWhiteSpace(phoneNumberId)))
        {
            saved = host;
        }

        if (saved is null)
        {
            return null;
        }

        string? accessToken = null, appSecret = null;
        if (saved.Mode == WhatsAppMode.Meta)
        {
            accessToken = await ResolveSecretAsync(saved.TenantId, saved.AccessTokenSecretKey, _host.AccessToken, cancellationToken);
            appSecret = await ResolveSecretAsync(saved.TenantId, saved.AppSecretSecretKey, _host.AppSecret, cancellationToken);
        }
        else if (saved.Mode == WhatsAppMode.Simulator && IsHostTenant(saved.TenantId) && _host.Mode == WhatsAppMode.Simulator)
        {
            // The simulator signs with the secrets of this process, whatever keys were saved.
            (accessToken, appSecret) = (_host.AccessToken, _host.AppSecret);
        }

        return new WhatsAppAccount(
            saved.TenantId,
            saved.Mode,
            saved.PhoneNumberId ?? phoneNumberId ?? _host.PhoneNumberId,
            saved.GraphApiVersion ?? _host.GraphApiVersion,
            accessToken,
            appSecret);
    }

    /// <summary>The webhook verify token of the host's tenant: the saved one when a key was saved, else the host's.</summary>
    public async ValueTask<string?> HostVerifyTokenAsync(CancellationToken cancellationToken = default)
        => await store.GetAsync(_host.TenantId, cancellationToken) is { Mode: WhatsAppMode.Meta, VerifyTokenSecretKey: { Length: > 0 } key }
            ? await ResolveSecretAsync(_host.TenantId, key, _host.VerifyToken, cancellationToken)
            : _host.VerifyToken;

    /// <summary>The tenant that holds the business number; the host's tenant when no saved configuration does.</summary>
    public async ValueTask<string> ResolveTenantAsync(string phoneNumberId, CancellationToken cancellationToken = default)
        => (await store.FindByPhoneNumberIdAsync(phoneNumberId, cancellationToken))?.TenantId ?? _host.TenantId;

    /// <summary>
    /// The value of a secret of the tenant. With no key named, the host's value for the host's tenant and null for any other:
    /// a tenant never gets the host's credentials by leaving the field empty.
    /// </summary>
    public async ValueTask<string?> ResolveSecretAsync(
        string tenantId, string? secretKey, string? hostValue, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return IsHostTenant(tenantId) ? hostValue : null;
        }

        return secrets is not null && encryption is not null
            && await secrets.GetAsync(tenantId, secretKey, cancellationToken) is { } record
                ? encryption.Decrypt(record.EncryptedValue, record.Iv)
                : null;
    }

    /// <inheritdoc />
    public async Task<WhatsAppConnectionResult> TestConnectionAsync(
        WhatsAppTenantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Mode == WhatsAppMode.Off)
        {
            return new(false, "WhatsApp is off.");
        }

        if (settings.Mode == WhatsAppMode.Simulator)
        {
            return new(true, "Simulator mode: nothing was sent to Meta.");
        }

        var phone = settings.PhoneNumberId;
        if (string.IsNullOrWhiteSpace(phone) || !phone.All(char.IsAsciiDigit))
        {
            return new(false, "The phone number id is missing or is not a number.");
        }

        if (GraphApiVersion.Normalize(settings.GraphApiVersion ?? _host.GraphApiVersion) is not { } version)
        {
            return new(false, "The Graph API version is not valid.");
        }

        var token = await ResolveSecretAsync(settings.TenantId, settings.AccessTokenSecretKey, _host.AccessToken, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new(false, "There is no access token.");
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{version}/{phone}?fields=verified_name,name_status,quality_rating");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var client = httpClients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new(false, $"The Graph API answered {(int)response.StatusCode}.");
            }

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return new(
                true, "Connected.",
                Read(body.RootElement, "verified_name"),
                Read(body.RootElement, "name_status"),
                Read(body.RootElement, "quality_rating"));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or FormatException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The exception text is not passed on: it can quote the request.
            return new(false, "The Graph API could not be read.");
        }
    }

    private static string? Read(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private bool IsHostTenant(string tenantId) => string.Equals(tenantId, _host.TenantId, StringComparison.Ordinal);

    private async ValueTask<bool> IsSetAsync(string tenantId, string? secretKey, string? hostValue, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(secretKey)
            ? IsHostTenant(tenantId) && !string.IsNullOrWhiteSpace(hostValue)
            : secrets is not null && await secrets.GetAsync(tenantId, secretKey, cancellationToken) is not null;
}
