using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>
/// Handles one update: a sender without an active link is ignored without an answer; an approval reply only records the
/// decision; any other text runs the router agent, and a paused call is offered for approval by reply. Audio of a linked sender
/// is transcribed first and then treated as text of voice origin; the answer is also spoken when the user turned that on.
/// </summary>
public sealed class TelegramUpdateProcessor(
    TelegramBotApiClient client,
    TelegramChannelOutboundSender sender,
    IOptions<TelegramOptions> options,
    IChannelSenderLinkStore links,
    ILogger<TelegramUpdateProcessor> logger,
    IAgentRuntime? agentRuntime = null,
    ChannelApprovalCoordinator? approvals = null,
    ChannelApprovalReplyHandler? replies = null,
    ITenantStore? tenants = null,
    TimeProvider? clock = null,
    IVoiceInputService? voiceInput = null,
    IVoiceSettingsStore? voiceSettings = null,
    IServiceScopeFactory? scopes = null,
    TelegramVoiceNoteEncoder? encoder = null,
    Lari.AI.Core.Runs.Domain.RunChannelMarks? channelMarks = null)
{
    private const int RememberedUpdates = 10_000;

    // The largest file getFile hands to a bot.
    private const long MaxBotDownloadBytes = 20 * 1024 * 1024;
    private const int DownloadTimeoutSeconds = 60;

    private readonly TelegramVoiceNoteEncoder _encoder = encoder ?? new TelegramVoiceNoteEncoder();

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly HashSet<long> _seen = [];
    private readonly Queue<long> _order = new();

    /// <summary>
    /// Processes an update received by long polling or by the authenticated webhook. Not safe for concurrent calls.
    /// </summary>
    public async Task ProcessAsync(JsonElement update, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsOn
            || TelegramUpdate.Read(update, settings.TenantId, settings.BotId, _clock.GetUtcNow()) is not { } read
            || !Remember(read.UpdateId))
        {
            return;
        }

        var message = read.Message;
        if (tenants is not null
            && await tenants.GetAsync(message.TenantId, cancellationToken) is { Status: not TenantStatus.Active })
        {
            return;
        }

        var link = await links.FindActiveAsync(
            message.TenantId, message.Channel, message.ChannelAccountId, message.SenderId, cancellationToken);
        if (link is null)
        {
            // The id is what an administrator needs to make the link; the text is not logged.
            logger.LogInformation("Ignored a Telegram message of the unlinked sender {SenderId}.", message.SenderId);
            return;
        }

        if (read.CallbackQueryId is { } callbackId)
        {
            await StopSpinnerAsync(callbackId, cancellationToken);
        }

        if (read.Audio is { } audio)
        {
            if ((replies is null && (agentRuntime is null || settings.RouterAgentId is null))
                || await TranscribeAsync(message, audio, link.UserId, cancellationToken) is not { } spoken)
            {
                return;
            }

            message = spoken;
        }

        if (replies is not null && await replies.TryHandleAsync(message, cancellationToken) != ChannelApprovalOutcome.NotHandled)
        {
            return;
        }

        if (read.CallbackQueryId is not null || agentRuntime is null || settings.RouterAgentId is not { } agentId
            || string.IsNullOrWhiteSpace(message.Text) || message.Text.StartsWith("/start", StringComparison.Ordinal))
        {
            return;
        }

        await RunAsync(message, agentId, link.UserId, cancellationToken);
    }

    private async Task RunAsync(InboundChannelMessage message, Guid agentId, string linkedUserId, CancellationToken cancellationToken)
    {
        var request = new AgentRunRequest(new AgentId(agentId), message.Text!)
        {
            RunId = Guid.CreateVersion7(),
            SessionId = SessionId(message).ToString(),
            TenantId = message.TenantId,
            // As in the other channels, the run is owned by the sender id, not by the linked user's permissions.
            UserId = message.SenderId,
            Channel = "telegram",
            ExecutionMode = AgentRunExecutionMode.Model,
            InputOrigin = message.InputOrigin
        };
        channelMarks?.Mark(request.RunId.Value, "telegram");
        var runId = new AgentRunId(request.RunId.Value);
        var output = new StringBuilder();
        var failed = false;
        var paused = false;
        var denied = false;

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.Value.AgentRunTimeoutSeconds)));
            try
            {
                await foreach (var agentEvent in agentRuntime!.RunAsync(request, timeout.Token))
                {
                    switch (agentEvent.Type)
                    {
                        case AgentRunEventType.OutputDeltaProduced when agentEvent.RunId == runId:
                            output.Append(agentEvent.Message);
                            break;
                        case AgentRunEventType.ApprovalRequested:
                            paused = true;
                            break;
                        // A refused call goes back to the model, which may still answer or ask for an approval.
                        case AgentRunEventType.ToolAuthorizationDenied:
                            denied = true;
                            break;
                        case AgentRunEventType.RunFailed:
                        case AgentRunEventType.RunCancelled:
                        case AgentRunEventType.BudgetExceeded:
                        case AgentRunEventType.ContextLimitExceeded:
                            failed = true;
                            break;
                    }
                }

                failed |= timeout.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failed = true;
            }
        }

        if (failed || (denied && !paused && output.ToString().Trim().Length == 0))
        {
            await SendAsync(message, options.Value.FailureMessage, cancellationToken);
        }
        else if (paused)
        {
            var offered = approvals is not null && await approvals.TryOfferAsync(
                new ChannelApprovalOffer(
                    message.TenantId, message.Channel, message.ChannelAccountId, message.ExternalConversationId,
                    message.SenderId, runId),
                cancellationToken);
            if (!offered)
            {
                await SendAsync(message, options.Value.ApprovalRequiredMessage, cancellationToken);
            }
        }
        else
        {
            var answer = output.ToString().Trim();
            await SendAsync(message, answer, cancellationToken);
            await SpeakAsync(message, linkedUserId, answer, cancellationToken);
        }
    }

    // The message with what was said as its text, or null after telling the sender why the audio was not used.
    private async Task<InboundChannelMessage?> TranscribeAsync(
        InboundChannelMessage message, TelegramAudio audio, string userId, CancellationToken cancellationToken)
    {
        if (voiceInput is null)
        {
            await SendAsync(message, TelegramVoiceMessages.Unavailable, cancellationToken);
            return null;
        }

        var limits = (voiceSettings is null ? null : await voiceSettings.GetLimitsAsync(message.TenantId, cancellationToken))
            ?? new VoiceLimitsOptions();
        var maxBytes = Math.Min(limits.MaxMessageBytes, MaxBotDownloadBytes);
        if (audio.DurationSeconds > limits.MaxChannelNoteSeconds)
        {
            await SendAsync(message, TelegramVoiceMessages.TooLong(limits.MaxChannelNoteSeconds), cancellationToken);
            return null;
        }

        if (audio.SizeBytes > maxBytes)
        {
            await SendAsync(message, TelegramVoiceMessages.TooLarge(maxBytes), cancellationToken);
            return null;
        }

        byte[]? bytes;
        try
        {
            var file = await client.CallAsync("getFile", new { file_id = audio.FileId }, 15, cancellationToken);
            if (!file.Ok || file.Result.ValueKind != JsonValueKind.Object
                || !file.Result.TryGetProperty("file_path", out var path) || path.GetString() is not { Length: > 0 } filePath)
            {
                logger.LogWarning("Telegram getFile failed with status {Status}.", file.StatusCode);
                await SendAsync(message, TelegramVoiceMessages.NotDownloaded, cancellationToken);
                return null;
            }

            bytes = await client.DownloadFileAsync(filePath, maxBytes, DownloadTimeoutSeconds, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // The exception is left out of the log: the request address holds the token.
            logger.LogWarning("A Telegram audio file could not be downloaded.");
            await SendAsync(message, TelegramVoiceMessages.NotDownloaded, cancellationToken);
            return null;
        }

        if (bytes is null)
        {
            await SendAsync(message, TelegramVoiceMessages.TooLarge(maxBytes), cancellationToken);
            return null;
        }

        VoiceTranscript transcript;
        try
        {
            transcript = await voiceInput.TranscribeAsync(
                new VoiceInputRequest(message.TenantId, userId, bytes, audio.MimeType, VoiceInputKind.ChannelNote)
                {
                    FileName = audio.FileName,
                    SessionId = SessionId(message).ToString()
                },
                cancellationToken);
        }
        catch (VoiceRefusedException refused)
        {
            await SendAsync(message, TelegramVoiceMessages.Refused(refused), cancellationToken);
            return null;
        }
        catch (LariException exception)
        {
            logger.LogWarning("A Telegram audio was not transcribed: {Category}.", exception.Category);
            await SendAsync(message, options.Value.FailureMessage, cancellationToken);
            return null;
        }

        if (transcript.Text.Length == 0)
        {
            await SendAsync(message, TelegramVoiceMessages.NoSpeech, cancellationToken);
            return null;
        }

        var text = string.IsNullOrWhiteSpace(message.Text) ? transcript.Text : $"{message.Text}\n{transcript.Text}";
        return message with { Text = text, InputOrigin = transcript.Origin };
    }

    // The text was already sent; the voice note is only added for a user who turned audio replies on.
    private async Task SpeakAsync(InboundChannelMessage to, string userId, string text, CancellationToken cancellationToken)
    {
        if (text.Length == 0 || voiceSettings is null || scopes is null
            || await voiceSettings.GetPreferencesAsync(to.TenantId, userId, cancellationToken) is not { ReplyWithAudioOnChannels: true })
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IVoiceReplyService>() is not { } speech)
            {
                await SendAsync(to, TelegramVoiceMessages.NotSpoken, cancellationToken);
                return;
            }

            var segments = new List<VoiceReplySegment>();
            await foreach (var segment in speech.SynthesizeAsync(
                new VoiceReplyRequest(to.TenantId, userId, text) { SessionId = SessionId(to).ToString() }, cancellationToken))
            {
                segments.Add(segment);
            }

            if (segments.Count == 0)
            {
                return;
            }

            var audio = await _encoder.EncodeAsync(segments, cancellationToken);
            var result = await sender.SendVoiceAsync(
                to.ExternalConversationId, audio,
                segments.Any(segment => segment.RestNotRead) ? TelegramVoiceMessages.RestNotRead : null,
                cancellationToken);
            if (!result.IsSuccess)
            {
                logger.LogWarning("A Telegram voice answer was not sent: {ErrorCode}.", result.ErrorCode);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Only the type: a transport failure may describe the request, whose address holds the token.
            logger.LogWarning("A Telegram voice answer could not be made: {Failure}.", exception.GetType().Name);
            await SendAsync(to, TelegramVoiceMessages.NotSpoken, cancellationToken);
        }
    }

    private async Task SendAsync(InboundChannelMessage to, string text, CancellationToken cancellationToken)
    {
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(TelegramChannelOutboundSender.MaxMessageCharacters, text.Length - start);
            // A surrogate pair stays whole.
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }

            var result = await sender.SendAsync(
                new OutboundChannelMessage(to.Channel, to.ChannelAccountId, to.ExternalConversationId, text.Substring(start, length)),
                cancellationToken);
            if (!result.IsSuccess)
            {
                logger.LogWarning("A Telegram answer was not sent: {ErrorCode}.", result.ErrorCode);
                return;
            }

            start += length;
        }
    }

    private async Task StopSpinnerAsync(string callbackId, CancellationToken cancellationToken)
    {
        try
        {
            await client.CallAsync("answerCallbackQuery", new { callback_query_id = callbackId }, 10, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // Cosmetic: the decision does not depend on it.
        }
    }

    // In memory: a redelivery after a restart is still stopped for approvals by the stored deciding message id.
    private bool Remember(long updateId)
    {
        if (!_seen.Add(updateId))
        {
            return false;
        }

        _order.Enqueue(updateId);
        if (_order.Count > RememberedUpdates)
        {
            _seen.Remove(_order.Dequeue());
        }

        return true;
    }

    // One conversation history per tenant, bot and person, stable across restarts.
    private static Guid SessionId(InboundChannelMessage message)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"telegram|{message.TenantId}|{message.ChannelAccountId}|{message.ExternalConversationId}"))[..16]);
}
