using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>
/// The default <see cref="IVoiceInputService"/>. Limits are checked before the engine is called, the engine is the one the tenant
/// named (never replaced by another), and cost is recorded by the tenant transcription provider under the usage scope opened here.
/// </summary>
public sealed class VoiceInputService(
    IVoiceSettingsStore settings,
    IVoiceActivityStore activity,
    IVoiceAudioConverter converter,
    ITranscriptionClientProvider engines,
    IVoiceAudioArchive? archive = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    ILogger<VoiceInputService>? logger = null) : IVoiceInputService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UserId);
        var limits = await settings.GetLimitsAsync(request.TenantId, cancellationToken).ConfigureAwait(false) ?? new VoiceLimitsOptions();

        if (request.Audio.LongLength > limits.MaxMessageBytes)
        {
            throw new VoiceRefusedException(
                VoiceRefusalReason.AudioTooLarge,
                string.Create(CultureInfo.InvariantCulture, $"The audio is larger than {limits.MaxMessageBytes / (1024.0 * 1024.0):0.#} MB. Record a shorter message."))
            {
                Limit = limits.MaxMessageBytes,
                Actual = request.Audio.LongLength,
            };
        }

        if (request.Audio.Length == 0)
        {
            throw new VoiceRefusedException(VoiceRefusalReason.UnreadableAudio, "The audio is empty. Record it again.");
        }

        var maxSeconds = request.Kind switch
        {
            VoiceInputKind.ConversationUtterance => limits.MaxUtteranceSeconds,
            VoiceInputKind.ChannelNote => limits.MaxChannelNoteSeconds,
            _ => limits.MaxMessageSeconds,
        };

        // Decoding goes past every accepted limit, so the refusal can usually name the real length.
        var ceiling = (int)VoiceLimitsOptions.ChannelNoteSecondsRange.Max + 1;
        var prepared = await converter.ConvertAsync(request.Audio, request.ContentType, ceiling, cancellationToken).ConfigureAwait(false);
        if (prepared.DurationSeconds > maxSeconds)
        {
            throw new VoiceRefusedException(
                VoiceRefusalReason.AudioTooLong,
                string.Create(CultureInfo.InvariantCulture, $"The audio is longer than {maxSeconds} seconds. Record a shorter message."))
            {
                Limit = maxSeconds,
                Actual = prepared.DurationSeconds >= ceiling ? null : (long)Math.Ceiling(prepared.DurationSeconds),
            };
        }

        var module = (await settings.GetEnginesAsync(request.TenantId, cancellationToken).ConfigureAwait(false) ?? new VoiceEngineOptions())
            .TranscriptionModule;
        var client = await ResolveAsync(module, request.TenantId, cancellationToken).ConfigureAwait(false);
        var preferences = await settings.GetPreferencesAsync(request.TenantId, request.UserId, cancellationToken).ConfigureAwait(false)
            ?? new VoicePreferences();
        var language = request.Language is { } asked
            ? (preferences with { Language = asked }).LanguageCode
            : preferences.LanguageCode;

        var seconds = (long)Math.Ceiling(prepared.DurationSeconds);
        var day = SpendCalendar.DayOf(_clock.GetUtcNow());
        if (!await activity.TryAddSecondsAsync(
                request.TenantId, request.UserId, day, seconds, limits.DailyMinutesPerUser * 60L, cancellationToken).ConfigureAwait(false))
        {
            var used = await activity.GetSecondsAsync(request.TenantId, request.UserId, day, cancellationToken).ConfigureAwait(false);
            throw new VoiceRefusedException(
                VoiceRefusalReason.DailyMinutesExhausted,
                string.Create(CultureInfo.InvariantCulture, $"The limit of {limits.DailyMinutesPerUser} voice minutes per day would be passed. Type the message or try tomorrow."))
            {
                Limit = limits.DailyMinutesPerUser,
                Actual = used / 60,
            };
        }

        TranscriptionResult result;
        try
        {
            using var scope = GenerationUsageScope.Begin(new GenerationUsageContext(request.TenantId, request.UserId, request.SessionId));
            result = await client.TranscribeAsync(
                new TranscriptionRequest(prepared.Wav, "audio/wav", "voice.wav", language), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await activity.RemoveSecondsAsync(request.TenantId, request.UserId, day, seconds, CancellationToken.None).ConfigureAwait(false);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                || exception is LariException { Category: LariErrorCategory.BudgetExceeded or LariErrorCategory.ProviderQuotaExceeded })
            {
                throw;
            }

            logger?.LogWarning(exception, "The transcription module {Module} failed.", module);
            throw Unavailable(exception);
        }

        var local = string.Equals(module, VoiceEngineOptions.LocalModuleName, StringComparison.OrdinalIgnoreCase);
        var mediaId = await KeepAsync(request, limits, cancellationToken).ConfigureAwait(false);
        var transcript = new VoiceTranscript(result.Text.Trim(), request.Kind.ToInputOrigin(), prepared.DurationSeconds, module, local)
        {
            ModelId = result.ModelId,
            Language = result.Language,
            AudioMediaId = mediaId,
        };

        if (audit is not null)
        {
            // Neither the audio nor the transcript is written to the trail.
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), request.TenantId, request.UserId, mediaId ?? string.Empty, SecurityAuditAction.VoiceTranscribed,
                    string.Create(CultureInfo.InvariantCulture, $"Engine {module}, {seconds} seconds, {request.Kind}, audio {(mediaId is null ? "not kept" : "kept")}."),
                    _clock.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }

        return transcript;
    }

    private async Task<ITranscriptionClient> ResolveAsync(string module, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await engines.GetClientAsync(module, tenantId, cancellationToken).ConfigureAwait(false) ?? throw Unavailable(null);
        }
        catch (ModuleNotEnabledException exception)
        {
            throw Unavailable(exception);
        }
    }

    // A transcript already made is still returned when the audio cannot be stored; the missing media id says it was not kept.
    private async Task<string?> KeepAsync(VoiceInputRequest request, VoiceLimitsOptions limits, CancellationToken cancellationToken)
    {
        if (archive is null || limits.AudioRetentionDays == 0
            || (request.Kind == VoiceInputKind.ConversationUtterance && !limits.StoreConversationAudio))
        {
            return null;
        }

        var source = request.Kind switch
        {
            VoiceInputKind.ConversationUtterance => "voice-conversation",
            VoiceInputKind.ChannelNote => "voice-channel",
            _ => "voice-message",
        };
        try
        {
            return await archive.SaveAsync(
                request.TenantId, request.UserId, request.Audio, FfmpegVoiceAudioConverter.BaseType(request.ContentType), source,
                request.SessionId, limits.AudioRetentionDays, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The voice audio was transcribed but could not be kept.");
            return null;
        }
    }

    private static VoiceRefusedException Unavailable(Exception? inner)
        => new(VoiceRefusalReason.EngineUnavailable, "Voice transcription is not available right now. Type the message.", inner);
}
