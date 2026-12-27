using Lari.AI.Core.Billing.Domain;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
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
/// Reads a reply aloud one sentence at a time with the tenant's speech module. Cost and safety checks are applied by the client the
/// provider hands out; a failing engine is never replaced by another one.
/// </summary>
public sealed class VoiceReplyService(
    ISpeechSynthesisClientProvider speechClients,
    IVoiceSettingsStore? settings = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    ILogger<VoiceReplyService>? logger = null,
    IVoiceActivityStore? activity = null) : IVoiceReplyService
{
    // Speaking rate at speed 1, used to reserve time before the audio exists.
    private const double CharactersPerSecond = 15;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async IAsyncEnumerable<VoiceReplySegment> SynthesizeAsync(
        VoiceReplyRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var preferences = (settings is null ? null : await settings.GetPreferencesAsync(request.TenantId, request.UserId, cancellationToken).ConfigureAwait(false))
            ?? new VoicePreferences();
        var limits = (settings is null ? null : await settings.GetLimitsAsync(request.TenantId, cancellationToken).ConfigureAwait(false))
            ?? new VoiceLimitsOptions();
        var engines = (settings is null ? null : await settings.GetEnginesAsync(request.TenantId, cancellationToken).ConfigureAwait(false))
            ?? new VoiceEngineOptions();

        if (limits.DailyMinutesPerUser == 0)
        {
            throw new VoiceRefusedException(VoiceRefusalReason.DailyMinutesExhausted, "Voice is not allowed: the daily limit is 0 minutes.")
            {
                Limit = 0
            };
        }

        var language = request.Language ?? preferences.Language;
        var sentences = SentenceSplitter.Split(SpokenTextCleaner.Clean(request.Text, language));

        var count = 0;
        var length = 0;
        var separator = request.SingleAudio ? 1 : 0;
        var limit = request.SingleAudio
            ? Math.Min(limits.MaxSpokenCharacters, VoiceReplyRequest.SingleAudioMaxCharacters)
            : limits.MaxSpokenCharacters;
        while (count < sentences.Count && length + sentences[count].Length <= limit)
            length += sentences[count++].Length + separator;
        var restNotRead = count < sentences.Count;
        if (count == 0)
            yield break;
        if (request.SingleAudio)
        {
            sentences = [string.Join(' ', sentences.Take(count))];
            count = 1;
        }

        var module = engines.SpeechModule;
        var client = await ResolveAsync(module, request.TenantId, cancellationToken).ConfigureAwait(false);
        var voice = string.IsNullOrWhiteSpace(request.VoiceId) ? preferences.VoiceId : request.VoiceId;
        var languageCode = (preferences with { Language = language }).LanguageCode;
        var speed = new Dictionary<string, string>
        {
            [VoiceSynthesisSettings.Speed] = (request.Speed ?? preferences.Speed).ToString(CultureInfo.InvariantCulture)
        };
        var local = string.Equals(module, VoiceEngineOptions.LocalModuleName, StringComparison.OrdinalIgnoreCase);

        var day = SpendCalendar.DayOf(_clock.GetUtcNow());
        var speakingRate = CharactersPerSecond * (request.Speed ?? preferences.Speed);
        var heardSeconds = 0d;
        var charged = 0L;

        var spoken = 0;
        try
        {
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Reserved before the engine is called, so a user with no time left costs nothing.
                var reserved = (long)Math.Ceiling(heardSeconds + (sentences[index].Length / speakingRate)) - charged;
                await ChargeAsync(request, day, reserved, limits, cancellationToken).ConfigureAwait(false);

                SpeechSynthesisResult result;
                try
                {
                    result = await SpeakAsync(
                        client,
                        new SpeechSynthesisRequest(
                            sentences[index], voice, OutputFormat: request.OutputFormat, LanguageCode: languageCode, Settings: speed),
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await RefundAsync(request, day, reserved).ConfigureAwait(false);
                    throw;
                }

                spoken += sentences[index].Length;
                var content = result.Content!;
                heardSeconds += result.Usage?.DurationSeconds
                    ?? AudioDuration.TryReadExactSeconds(content, result.ContentType)
                    ?? result.DurationSeconds
                    ?? sentences[index].Length / speakingRate;
                charged += reserved;

                // The day is settled with the real length; audio that would pass the limit is not played.
                var difference = (long)Math.Ceiling(heardSeconds) - charged;
                if (difference > 0)
                {
                    try
                    {
                        await ChargeAsync(request, day, difference, limits, cancellationToken).ConfigureAwait(false);
                    }
                    catch (VoiceRefusedException)
                    {
                        await RefundAsync(request, day, reserved).ConfigureAwait(false);
                        throw;
                    }
                }
                else
                {
                    await RefundAsync(request, day, -difference).ConfigureAwait(false);
                }

                charged += difference;
                yield return new VoiceReplySegment(index, sentences[index], content, result.ContentType, module, local)
                {
                    IsLast = index == count - 1,
                    RestNotRead = restNotRead
                };
            }
        }
        finally
        {
            // Also after an interruption: what was synthesized is on record.
            if (spoken > 0)
                await AuditAsync(request, module, spoken).ConfigureAwait(false);
        }
    }

    private async Task<ISpeechSynthesisClient> ResolveAsync(string module, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await speechClients.GetClientAsync(module, tenantId, cancellationToken).ConfigureAwait(false)
                ?? throw Unavailable();
        }
        catch (ModuleNotEnabledException exception)
        {
            throw Unavailable(exception);
        }
    }

    private async Task ChargeAsync(
        VoiceReplyRequest request, DateOnly day, long seconds, VoiceLimitsOptions limits, CancellationToken cancellationToken)
    {
        if (activity is null || await activity.TryAddSecondsAsync(
                request.TenantId, request.UserId, day, seconds, limits.DailyMinutesPerUser * 60L, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var used = await activity.GetSecondsAsync(request.TenantId, request.UserId, day, cancellationToken).ConfigureAwait(false);
        throw new VoiceRefusedException(
            VoiceRefusalReason.DailyMinutesExhausted,
            string.Create(CultureInfo.InvariantCulture, $"The limit of {limits.DailyMinutesPerUser} voice minutes per day would be passed. Read the reply or try tomorrow."))
        {
            Limit = limits.DailyMinutesPerUser,
            Actual = used / 60
        };
    }

    private Task RefundAsync(VoiceReplyRequest request, DateOnly day, long seconds)
        => activity is null || seconds <= 0
            ? Task.CompletedTask
            : activity.RemoveSecondsAsync(request.TenantId, request.UserId, day, seconds, CancellationToken.None);

    private async Task<SpeechSynthesisResult> SpeakAsync(
        ISpeechSynthesisClient client, SpeechSynthesisRequest request, CancellationToken cancellationToken)
    {
        SpeechSynthesisResult result;
        try
        {
            result = await client.SynthesizeAsync(request, cancellationToken).ConfigureAwait(false);
        }
        // Budget and safety refusals keep their own message.
        catch (Exception exception) when (exception is not LariException && !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "The speech engine failed.");
            throw Unavailable(exception);
        }

        return result.Content is { Length: > 0 } ? result : throw Unavailable();
    }

    private static VoiceRefusedException Unavailable(Exception? inner = null)
        => new(VoiceRefusalReason.EngineUnavailable, "The speech engine is not available.", inner);

    private async Task AuditAsync(VoiceReplyRequest request, string module, int characters)
    {
        if (audit is null)
            return;

        try
        {
            var detail = JsonSerializer.Serialize(new { engine = module, characters });
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), request.TenantId, request.UserId, request.SessionId ?? string.Empty,
                    SecurityAuditAction.VoiceSynthesized, detail, _clock.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Could not audit a spoken reply.");
        }
    }
}
