using Lari.AI.Core.Billing.Domain;
using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Voice messages and voice settings of the caller, and the voice limits and engines of the tenant. When the host did not register
/// voice input every route answers 404 <c>voice_not_configured</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/voice")]
public sealed class VoiceController(
    IVoiceInputService? input = null,
    IVoiceSettingsStore? settings = null,
    IVoiceActivityStore? activity = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null) : ControllerBase
{
    /// <summary>The version of the notice a user accepts before the microphone is used; a new text takes a new version.</summary>
    public const string ConsentVersion = "1";

    private const long MultipartOverheadBytes = 64 * 1024;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The body of <c>POST consent</c>.</summary>
    /// <param name="Version">The version of the notice the user saw.</param>
    public sealed record ConsentRequest(string? Version);

    /// <summary>The voice settings of a tenant; a part left out stays as it is.</summary>
    /// <param name="Limits">The limits.</param>
    /// <param name="Engines">The provider modules.</param>
    public sealed record TenantVoiceSettings(VoiceLimitsOptions? Limits, VoiceEngineOptions? Engines);

    /// <summary>
    /// <c>POST api/lari/voice/transcriptions</c> (multipart: one <c>file</c>, optional <c>language</c>, <c>sessionId</c> and
    /// <c>kind</c> = <c>message</c> or <c>conversation</c>): the text of a recorded message, for the user to review and send.
    /// </summary>
    /// <returns>
    /// 200 with the transcript; 400 for a bad form; 409 <c>voice_consent_required</c>; 413, 415, 422, 429 or 503 with the reason,
    /// the limit and the actual value when the audio is refused.
    /// </returns>
    [HttpPost("transcriptions")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MediaUploadPolicy)]
    public async Task<IActionResult> Transcribe(CancellationToken cancellationToken)
    {
        if (input is null || settings is null || activity is null)
        {
            return NotConfigured();
        }

        var (tenantId, userId) = Caller();
        if (userId.Length == 0)
        {
            return Unauthorized();
        }

        if ((await activity.GetConsentAsync(tenantId, userId, cancellationToken))?.Version != ConsentVersion)
        {
            return Conflict(new { code = "voice_consent_required", message = "Accept the voice notice before recording.", version = ConsentVersion });
        }

        if (!Request.HasFormContentType)
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { code = "voice_form_required", message = "Send the audio as a multipart form with one file." });
        }

        var limits = await settings.GetLimitsAsync(tenantId, cancellationToken) ?? new VoiceLimitsOptions();
        var sizeFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = limits.MaxMessageBytes + MultipartOverheadBytes;
        }

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge(limits);
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return BadRequest(new { code = "voice_form_invalid", message = "The multipart upload could not be read." });
        }

        if (form.Files.Count != 1)
        {
            return BadRequest(new { code = "voice_one_file", message = "Send exactly one audio file." });
        }

        var file = form.Files[0];
        if (file.Length > limits.MaxMessageBytes)
        {
            return TooLarge(limits);
        }

        VoiceInputKind kind;
        switch (form["kind"].ToString().ToLowerInvariant())
        {
            case "" or "message":
                kind = VoiceInputKind.Message;
                break;
            case "conversation":
                kind = VoiceInputKind.ConversationUtterance;
                break;
            default:
                return BadRequest(new { code = "voice_invalid_kind", message = "kind must be 'message' or 'conversation'." });
        }

        using var audio = new MemoryStream();
        await file.CopyToAsync(audio, cancellationToken);
        try
        {
            var transcript = await input.TranscribeAsync(
                new VoiceInputRequest(tenantId, userId, audio.ToArray(), file.ContentType, kind)
                {
                    FileName = file.FileName,
                    Language = NullIfBlank(form["language"].ToString()),
                    SessionId = NullIfBlank(form["sessionId"].ToString()),
                },
                cancellationToken);
            return Ok(new
            {
                text = transcript.Text,
                origin = transcript.Origin.ToString(),
                durationSeconds = transcript.DurationSeconds,
                language = transcript.Language,
                confidence = transcript.Confidence,
                engine = transcript.Engine,
                processedLocally = transcript.ProcessedLocally,
                audioMediaId = transcript.AudioMediaId,
            });
        }
        catch (VoiceRefusedException refused)
        {
            return Refused(refused);
        }
    }

    /// <summary><c>GET api/lari/voice/limits</c>: the limits a recording screen needs, readable by any signed-in user.</summary>
    [HttpGet("limits")]
    public async Task<IActionResult> GetLimits(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return NotConfigured();
        }

        var limits = await settings.GetLimitsAsync(Caller().TenantId, cancellationToken) ?? new VoiceLimitsOptions();
        return Ok(new { maxMessageSeconds = limits.MaxMessageSeconds, maxMessageBytes = limits.MaxMessageBytes });
    }

    /// <summary><c>GET api/lari/voice/consent</c>: the notice version in force and whether the caller accepted it.</summary>
    [HttpGet("consent")]
    public async Task<IActionResult> GetConsent(CancellationToken cancellationToken)
    {
        if (activity is null)
        {
            return NotConfigured();
        }

        var (tenantId, userId) = Caller();
        var consent = await activity.GetConsentAsync(tenantId, userId, cancellationToken);
        return Ok(new { version = ConsentVersion, accepted = consent?.Version == ConsentVersion, acceptedAt = consent?.AcceptedAt });
    }

    /// <summary><c>POST api/lari/voice/consent</c>: records that the caller accepted the notice.</summary>
    [HttpPost("consent")]
    public async Task<IActionResult> AcceptConsent([FromBody] ConsentRequest body, CancellationToken cancellationToken)
    {
        if (activity is null)
        {
            return NotConfigured();
        }

        var (tenantId, userId) = Caller();
        if (userId.Length == 0)
        {
            return Unauthorized();
        }

        if (body.Version != ConsentVersion)
        {
            return Conflict(new { code = "voice_consent_outdated", message = "The voice notice changed. Read it again.", version = ConsentVersion });
        }

        var now = _clock.GetUtcNow();
        await activity.SaveConsentAsync(tenantId, userId, new VoiceConsent(ConsentVersion, now), cancellationToken);
        await AuditAsync(tenantId, userId, "voice-consent", SecurityAuditAction.VoiceConsentAccepted, $"Voice notice version {ConsentVersion}.", now);
        return NoContent();
    }

    /// <summary><c>GET api/lari/voice/preferences</c>: the caller's preferences, the defaults when none were saved.</summary>
    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return NotConfigured();
        }

        var (tenantId, userId) = Caller();
        return Ok(await settings.GetPreferencesAsync(tenantId, userId, cancellationToken) ?? new VoicePreferences());
    }

    /// <summary><c>PUT api/lari/voice/preferences</c>: saves the caller's preferences.</summary>
    [HttpPut("preferences")]
    public async Task<IActionResult> SavePreferences([FromBody] VoicePreferences preferences, CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return NotConfigured();
        }

        var (tenantId, userId) = Caller();
        if (userId.Length == 0)
        {
            return Unauthorized();
        }

        var errors = preferences.Validate();
        if (errors.Count > 0)
        {
            return BadRequest(new { code = "voice_invalid_preferences", message = string.Join(' ', errors), errors });
        }

        await settings.SavePreferencesAsync(tenantId, userId, preferences, cancellationToken);
        return Ok(preferences);
    }

    /// <summary><c>GET api/lari/voice/settings</c>: the tenant's limits and engines with the accepted range of each limit.</summary>
    [HttpGet("settings")]
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return NotConfigured();
        }

        var (tenantId, _) = Caller();
        var usedToday = activity is null
            ? null
            : await activity.ListSecondsAsync(tenantId, SpendCalendar.DayOf(_clock.GetUtcNow()), cancellationToken);
        return Ok(new
        {
            usageToday = usedToday is null ? null : new
            {
                seconds = usedToday.Values.Sum(),
                people = usedToday.Count,
                byPerson = usedToday.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new { userId = entry.Key, seconds = entry.Value }).ToArray(),
            },
            limits = await settings.GetLimitsAsync(tenantId, cancellationToken) ?? new VoiceLimitsOptions(),
            engines = await settings.GetEnginesAsync(tenantId, cancellationToken) ?? new VoiceEngineOptions(),
            ranges = new
            {
                maxMessageSeconds = VoiceLimitsOptions.MessageSecondsRange,
                maxMessageBytes = VoiceLimitsOptions.MessageBytesRange,
                maxUtteranceSeconds = VoiceLimitsOptions.UtteranceSecondsRange,
                endOfSpeechSilenceMilliseconds = VoiceLimitsOptions.EndOfSpeechSilenceRange,
                dailyMinutesPerUser = VoiceLimitsOptions.DailyMinutesRange,
                maxSpokenCharacters = VoiceLimitsOptions.SpokenCharactersRange,
                audioRetentionDays = VoiceLimitsOptions.AudioRetentionDaysRange,
                conversationSessionMinutes = VoiceLimitsOptions.ConversationSessionMinutesRange,
                conversationIdleSeconds = VoiceLimitsOptions.ConversationIdleSecondsRange,
                maxChannelNoteSeconds = VoiceLimitsOptions.ChannelNoteSecondsRange,
            },
        });
    }

    /// <summary><c>PUT api/lari/voice/settings</c>: saves the limits, the engines or both.</summary>
    [HttpPut("settings")]
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    public async Task<IActionResult> SaveSettings([FromBody] TenantVoiceSettings body, CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return NotConfigured();
        }

        var errors = body.Limits?.Validate().ToList() ?? [];
        if (body.Engines is { } named
            && (string.IsNullOrWhiteSpace(named.TranscriptionModule) || string.IsNullOrWhiteSpace(named.SpeechModule)))
        {
            errors.Add("Both engine modules are required.");
        }

        if (errors.Count > 0)
        {
            return BadRequest(new { code = "voice_invalid_settings", message = string.Join(' ', errors), errors });
        }

        var (tenantId, userId) = Caller();
        if (body.Limits is { } limits)
        {
            await settings.SaveLimitsAsync(tenantId, limits, cancellationToken);
        }

        if (body.Engines is { } engines)
        {
            await settings.SaveEnginesAsync(tenantId, engines, cancellationToken);
        }

        await AuditAsync(
            tenantId, userId, "voice-settings", SecurityAuditAction.VoiceSettingsChanged,
            $"Limits {(body.Limits is null ? "unchanged" : "saved")}, engines {(body.Engines is null ? "unchanged" : $"{body.Engines.TranscriptionModule} and {body.Engines.SpeechModule}")}.",
            _clock.GetUtcNow());
        return NoContent();
    }

    private async Task AuditAsync(string tenantId, string userId, string identifier, SecurityAuditAction action, string detail, DateTimeOffset at)
    {
        if (audit is not null)
        {
            // Not the request token: the change is made, so its trace must be written.
            await audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, userId, identifier, action, detail, at), CancellationToken.None);
        }
    }

    private ObjectResult Refused(VoiceRefusedException refused)
    {
        var (status, code) = refused.Reason switch
        {
            VoiceRefusalReason.AudioTooLarge => (StatusCodes.Status413PayloadTooLarge, "voice_audio_too_large"),
            VoiceRefusalReason.AudioTooLong => (StatusCodes.Status413PayloadTooLarge, "voice_audio_too_long"),
            VoiceRefusalReason.DailyMinutesExhausted => (StatusCodes.Status429TooManyRequests, "voice_daily_minutes_exhausted"),
            VoiceRefusalReason.UnsupportedFormat => (StatusCodes.Status415UnsupportedMediaType, "voice_unsupported_format"),
            VoiceRefusalReason.UnreadableAudio => (StatusCodes.Status422UnprocessableEntity, "voice_unreadable_audio"),
            _ => (StatusCodes.Status503ServiceUnavailable, "voice_engine_unavailable"),
        };
        return StatusCode(status, new { code, message = refused.Message, limit = refused.Limit, actual = refused.Actual });
    }

    private ObjectResult TooLarge(VoiceLimitsOptions limits)
        => StatusCode(StatusCodes.Status413PayloadTooLarge, new
        {
            code = "voice_audio_too_large",
            message = $"The audio is larger than {limits.MaxMessageBytes / (1024 * 1024)} MB. Record a shorter message.",
            limit = limits.MaxMessageBytes,
        });

    private NotFoundObjectResult NotConfigured()
        => NotFound(new { code = "voice_not_configured", message = "Voice is not configured on this host." });

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private (string TenantId, string UserId) Caller()
        => (User.FindFirstValue(LariClaimTypes.TenantId) ?? "default", User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty);
}
