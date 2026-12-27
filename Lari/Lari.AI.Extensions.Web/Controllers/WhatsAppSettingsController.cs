using System.Security.Claims;
using System.Text.RegularExpressions;
using Lari.AI.Api.Security;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Body of <c>PUT api/admin/channels/whatsapp/settings</c>. A secret field names a key of the secret store: absent keeps the saved
/// one, empty removes it. <c>Audience</c> (team or public) works the same way. The other fields replace what is saved.
/// </summary>
public sealed record SaveWhatsAppSettingsRequest(
    string? Mode,
    string? PhoneNumberId,
    string? WabaId,
    string? GraphApiVersion,
    Guid? RouterAgentId,
    string? AccessTokenSecretKey,
    string? AppSecretSecretKey,
    string? VerifyTokenSecretKey,
    string? Audience = null);

/// <summary>A secret as the API shows it: its reference and whether there is a value, never the value.</summary>
public sealed record WhatsAppSecretView(string? Key, bool Set);

/// <summary>The WhatsApp configuration as the API returns it.</summary>
public sealed record WhatsAppSettingsView(
    string Mode,
    string? PhoneNumberId,
    string? WabaId,
    string? GraphApiVersion,
    Guid? RouterAgentId,
    WhatsAppSecretView AccessToken,
    WhatsAppSecretView AppSecret,
    WhatsAppSecretView VerifyToken,
    bool FromHost,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    string? Audience = null);

/// <summary>
/// The WhatsApp configuration of the tenant at <c>api/admin/channels/whatsapp</c> (<c>lari.channels.manage</c>). Changing which
/// secrets it uses also needs <c>lari.secrets.manage</c>. Answers 404 when the host did not register the channel.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ChannelsManage)]
[RequireTenantClaim]
[Route("api/admin/channels/whatsapp")]
public sealed partial class WhatsAppSettingsController(
    ISecretStore secrets,
    IWhatsAppSettingsService? whatsApp = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null) : ControllerBase
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET settings</c>. The configuration in force.</summary>
    [HttpGet("settings")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => whatsApp is null ? NotFound() : Ok(View(await whatsApp.GetAsync(TenantId, cancellationToken)));

    /// <summary>
    /// <c>PUT settings</c>. Saves the configuration. 400 for an invalid value, or when switching to Meta without everything set
    /// and a successful test; 403 when the secret references change without <c>lari.secrets.manage</c>; 409 when another
    /// organization holds the phone number id.
    /// </summary>
    [HttpPut("settings")]
    public async Task<IActionResult> Save([FromBody] SaveWhatsAppSettingsRequest request, CancellationToken cancellationToken)
    {
        if (whatsApp is null)
        {
            return NotFound();
        }

        var current = (await whatsApp.GetAsync(TenantId, cancellationToken)).Settings;
        if (!TryParseMode(request.Mode, out var mode))
        {
            return Invalid("The mode must be off, simulator or meta.");
        }

        var phone = Clean(request.PhoneNumberId);
        var waba = Clean(request.WabaId);
        var version = Clean(request.GraphApiVersion);
        if ((phone is not null && !Number().IsMatch(phone)) || (waba is not null && !Number().IsMatch(waba)))
        {
            return Invalid("The phone number id and the account id are numbers of up to 32 digits.");
        }

        if (version is not null && !Version().IsMatch(version))
        {
            return Invalid("The Graph API version is vMAJOR.MINOR, for example v27.0.");
        }

        var audience = Reference(request.Audience, current.Audience)?.ToLowerInvariant();
        if (audience is not (null or "team" or "public"))
        {
            return Invalid("The audience must be team or public.");
        }

        var settings = new WhatsAppTenantSettings
        {
            Audience = audience,
            TenantId = TenantId,
            Mode = mode,
            PhoneNumberId = phone,
            WabaId = waba,
            GraphApiVersion = version,
            RouterAgentId = request.RouterAgentId,
            AccessTokenSecretKey = Reference(request.AccessTokenSecretKey, current.AccessTokenSecretKey),
            AppSecretSecretKey = Reference(request.AppSecretSecretKey, current.AppSecretSecretKey),
            VerifyTokenSecretKey = Reference(request.VerifyTokenSecretKey, current.VerifyTokenSecretKey),
            UpdatedAt = _clock.GetUtcNow(),
            UpdatedBy = UserId
        };

        var changed = new (string Name, string? Before, string? After)[]
            {
                ("accessToken", current.AccessTokenSecretKey, settings.AccessTokenSecretKey),
                ("appSecret", current.AppSecretSecretKey, settings.AppSecretSecretKey),
                ("verifyToken", current.VerifyTokenSecretKey, settings.VerifyTokenSecretKey)
            }
            .Where(entry => entry.Before != entry.After)
            .ToArray();
        if (changed.Length > 0 && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return AccessResponses.PermissionRequired(
                LariPermissions.SecretsManage, "Choosing which secrets the channel uses also requires it.");
        }

        foreach (var (_, _, key) in changed)
        {
            // The rejected text is not echoed: somebody may have pasted the secret itself here.
            if (key is not null
                && (!SecretKey().IsMatch(key) || McpOAuthSecretKeys.IsReserved(key)
                    || await secrets.GetAsync(TenantId, key, cancellationToken) is null))
            {
                return Invalid("A secret field must name an existing secret. Save the value in Secrets first.");
            }
        }

        if (mode == WhatsAppMode.Meta
            && (current.Mode != WhatsAppMode.Meta || current.PhoneNumberId != phone
                || current.GraphApiVersion != version || changed.Length > 0))
        {
            var described = await whatsApp.DescribeAsync(settings, cancellationToken);
            if (phone is null || !described.AccessTokenSet || !described.AppSecretSet || !described.VerifyTokenSet)
            {
                return Invalid("Meta mode needs the phone number id, the access token, the app secret and the verify token.");
            }

            var test = await whatsApp.TestConnectionAsync(settings, cancellationToken);
            if (!test.Ok)
            {
                return Invalid("The connection test failed. " + test.Message);
            }
        }

        if (!await whatsApp.TrySaveAsync(settings, cancellationToken))
        {
            return Conflict(new { message = "This phone number id is already in use." });
        }

        if (audit is not null)
        {
            // Not the request token: the change is made, so its trace must be written.
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), TenantId, UserId, "whatsapp-settings", SecurityAuditAction.WhatsAppSettingsChanged,
                    $"Mode {current.Mode} to {mode}, audience {current.Audience ?? "default"} to {audience ?? "default"}, phone number id {phone ?? "none"}, secrets changed: "
                        + (changed.Length == 0 ? "none" : string.Join(", ", changed.Select(entry => entry.Name))) + ".",
                    _clock.GetUtcNow()),
                CancellationToken.None);
        }

        return Ok(View(await whatsApp.GetAsync(TenantId, cancellationToken)));
    }

    /// <summary><c>POST test-connection</c>. Reads the saved phone number at the Graph API; no message is sent.</summary>
    [HttpPost("test-connection")]
    public async Task<IActionResult> TestConnection(CancellationToken cancellationToken)
    {
        if (whatsApp is null)
        {
            return NotFound();
        }

        var current = await whatsApp.GetAsync(TenantId, cancellationToken);
        return Ok(await whatsApp.TestConnectionAsync(current.Settings, cancellationToken));
    }

    private static WhatsAppSettingsView View(EffectiveWhatsAppSettings effective)
    {
        var settings = effective.Settings;
        return new WhatsAppSettingsView(
            settings.Mode.ToString().ToLowerInvariant(),
            settings.PhoneNumberId,
            settings.WabaId,
            settings.GraphApiVersion,
            settings.RouterAgentId,
            new(settings.AccessTokenSecretKey, effective.AccessTokenSet),
            new(settings.AppSecretSecretKey, effective.AppSecretSet),
            new(settings.VerifyTokenSecretKey, effective.VerifyTokenSet),
            effective.FromHost,
            settings.UpdatedAt,
            settings.UpdatedBy,
            settings.Audience);
    }

    private static bool TryParseMode(string? value, out WhatsAppMode mode)
    {
        foreach (var candidate in Enum.GetValues<WhatsAppMode>())
        {
            if (string.Equals(candidate.ToString(), value?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                mode = candidate;
                return true;
            }
        }

        mode = WhatsAppMode.Off;
        return false;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Reference(string? requested, string? current) => requested is null ? current : Clean(requested);

    private BadRequestObjectResult Invalid(string message) => BadRequest(new { message });

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    [GeneratedRegex(@"^[0-9]{1,32}\z")]
    private static partial Regex Number();

    [GeneratedRegex(@"^[vV]?[0-9]{1,3}\.[0-9]{1,2}\z")]
    private static partial Regex Version();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}\z")]
    private static partial Regex SecretKey();
}
