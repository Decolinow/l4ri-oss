using System.Globalization;
using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Api.Controllers;

/// <summary>The WhatsApp notices a person wants and their quiet hours. <paramref name="TimeZone"/> is the zone of the hours.</summary>
public sealed record MyWhatsAppNotices(
    bool Approvals, bool Reviews, bool Spend, bool Videos, bool Failures, bool Digest,
    bool QuietHours, int QuietStart, int QuietEnd, string TimeZone, bool VideoReady);

/// <summary>Body of <c>PUT api/me/channels/whatsapp/notices</c>; a field left out keeps its stored value.</summary>
public sealed record UpdateMyWhatsAppNotices(
    bool? Approvals, bool? Reviews, bool? Spend, bool? Videos, bool? Failures, bool? Digest,
    bool? QuietHours, int? QuietStart, int? QuietEnd, bool? VideoReady = null);

/// <summary>
/// The signed-in user's own notice choices, kept among their preferences (<c>whatsapp*</c> keys). Only the essential notices (approvals
/// waiting, failed publications and finished videos) are on until the person chooses; the others are off until turned on. Quiet hours are off until turned on. The default quiet hours and zone are the host's <c>Lari:WhatsAppNotices</c> settings.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/me/channels/whatsapp/notices")]
public sealed class MeWhatsAppNoticesController(
    IConfiguration configuration,
    IUserPreferencesStore? preferences = null,
    TimeProvider? clock = null,
    Lari.AI.Core.ChannelSettings.IWhatsAppRulesStore? rules = null) : ControllerBase
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET</c>. Returns 200, or 501 on a host that stores no preferences.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (preferences is null)
        {
            return NotSupported();
        }

        var stored = await preferences.GetAsync(TenantId, UserId, cancellationToken);
        return Ok(await ReadAsync(stored?.Values, cancellationToken));
    }

    /// <summary><c>PUT</c>. Changes the choices and leaves the other preferences as they are. Returns 200, 400 or 501.</summary>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] UpdateMyWhatsAppNotices request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (preferences is null)
        {
            return NotSupported();
        }

        var stored = await preferences.GetAsync(TenantId, UserId, cancellationToken);
        var values = new Dictionary<string, string>(stored?.Values ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        Set(values, "whatsappNoticeApprovals", request.Approvals);
        Set(values, "whatsappNoticeReviews", request.Reviews);
        Set(values, "whatsappNoticeSpend", request.Spend);
        Set(values, "whatsappNoticeVideos", request.Videos);
        Set(values, "whatsappNoticeFailures", request.Failures);
        Set(values, "whatsappNoticeDigest", request.Digest);
        Set(values, "whatsappNoticeVideoReady", request.VideoReady);
        Set(values, "whatsappQuietHours", request.QuietHours);
        if (request.QuietStart is { } start)
        {
            values["whatsappQuietStart"] = start.ToString(CultureInfo.InvariantCulture);
        }

        if (request.QuietEnd is { } end)
        {
            values["whatsappQuietEnd"] = end.ToString(CultureInfo.InvariantCulture);
        }

        var error = UserPreferencesPolicy.Validate(values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal));
        if (error is not null)
        {
            return BadRequest(new { message = error });
        }

        var saved = await preferences.UpsertAsync(
            new UserPreferences(TenantId, UserId, values, _clock.GetUtcNow()), cancellationToken);
        return Ok(await ReadAsync(saved.Values, cancellationToken));
    }

    private static void Set(Dictionary<string, string> values, string key, bool? on)
    {
        if (on is { } value)
        {
            values[key] = value ? "on" : "off";
        }
    }

    private async ValueTask<MyWhatsAppNotices> ReadAsync(
        IReadOnlyDictionary<string, string>? values, CancellationToken cancellationToken)
    {
        var saved = rules is null ? null : await rules.GetAsync(TenantId, cancellationToken);
        var section = configuration.GetSection("Lari:WhatsAppNotices");
        bool On(string key, bool fallback = false) => values?.GetValueOrDefault(key) is { } choice ? choice == "on" : fallback;
        int Hour(string key, string setting, int fallback)
            => int.TryParse(values?.GetValueOrDefault(key) ?? (saved is null ? section[setting] : null), CultureInfo.InvariantCulture, out var hour)
                && hour is >= 0 and <= 23
                    ? hour
                    : fallback;

        return new MyWhatsAppNotices(
            On("whatsappNoticeApprovals", true), On("whatsappNoticeReviews"), On("whatsappNoticeSpend"), On("whatsappNoticeVideos"),
            On("whatsappNoticeFailures", true), On("whatsappNoticeDigest"),
            // Off until the person turns it on, unless the organization set quiet hours of its own.
            values?.GetValueOrDefault("whatsappQuietHours") is { } quiet ? quiet == "on" : saved is not null && saved.QuietFromHour != saved.QuietToHour,
            Hour("whatsappQuietStart", "QuietStartHour", saved?.QuietFromHour ?? 22),
            Hour("whatsappQuietEnd", "QuietEndHour", saved?.QuietToHour ?? 7),
            section["TimeZoneId"] ?? "America/Sao_Paulo",
            On("whatsappNoticeVideoReady", true));
    }

    private ObjectResult NotSupported()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host does not store user preferences." });

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}
