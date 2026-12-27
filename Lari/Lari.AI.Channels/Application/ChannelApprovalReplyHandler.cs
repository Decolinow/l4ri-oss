using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Channels.Application;

/// <summary>What an inbound message did to an approval.</summary>
public enum ChannelApprovalOutcome
{
    /// <summary>Not about an approval: the channel handles the message as usual.</summary>
    NotHandled,
    /// <summary>Approved.</summary>
    Approved,
    /// <summary>Rejected.</summary>
    Rejected,
    /// <summary>A redelivery of the message that already decided.</summary>
    Duplicate,
    /// <summary>Not accepted; nothing was decided.</summary>
    Refused,
    /// <summary>Neither yes nor no.</summary>
    Unclear,
    /// <summary>The window had ended.</summary>
    Expired,
    /// <summary>Already decided elsewhere.</summary>
    AlreadyDecided,
    /// <summary>The decision failed; the console shows what happened.</summary>
    Failed,
    /// <summary>A medium-risk approval waits for the authenticator code; nothing is decided yet.</summary>
    AwaitingCode
}

/// <summary>
/// Takes a channel message before it starts a run. It only records a decision, through the same service as the console; the
/// model has no way to call it.
/// </summary>
public sealed class ChannelApprovalReplyHandler(
    ChannelApprovalOptions options,
    ChannelApprovalCoordinator coordinator,
    IChannelApprovalPromptStore prompts,
    IChannelSenderLinkStore links,
    IToolDecisionService decisions,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    ChannelStepUpVerifier? stepUp = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Handles <paramref name="message"/>, which must come from a transport that verified its origin. Anything but
    /// <see cref="ChannelApprovalOutcome.NotHandled"/> means the message must not start a run.
    /// </summary>
    public async Task<ChannelApprovalOutcome> TryHandleAsync(InboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!await coordinator.IsOnAsync(message.TenantId, message.Channel, cancellationToken))
        {
            return ChannelApprovalOutcome.NotHandled;
        }

        var conversation = new ChannelConversationKey(
            message.TenantId, ChannelSenderLink.NormalizeChannel(message.Channel), message.ChannelAccountId, message.ExternalConversationId);
        if (await prompts.GetByDecidingMessageAsync(conversation, message.ExternalMessageId, cancellationToken) is not null)
        {
            return ChannelApprovalOutcome.Duplicate;
        }

        var reply = ChannelApprovalReplyParser.Parse(message, options);
        var answers = reply.Kind != ChannelApprovalReplyKind.Unclear;
        var senderId = ChannelSenderLink.NormalizeSender(message.SenderId);
        var prompt = await prompts.GetOpenAsync(conversation, cancellationToken);
        if (prompt is null)
        {
            return await ReplyToClosedAsync(conversation, senderId, reply, cancellationToken);
        }

        var now = _clock.GetUtcNow();
        if (now >= prompt.ExpiresAt)
        {
            await CloseAsync(prompt, ChannelApprovalPromptState.Expired, null, cancellationToken);
            return answers
                ? await AnswerAsync(conversation, options.ExpiredMessage, ChannelApprovalOutcome.Expired, cancellationToken)
                : ChannelApprovalOutcome.NotHandled;
        }

        var link = await links.FindActiveAsync(conversation.TenantId, conversation.Channel, conversation.ChannelAccountId, senderId, cancellationToken);
        if (link is null || link.UserId != prompt.ApproverUserId || senderId != prompt.SenderId)
        {
            return answers
                ? await RefuseAsync(prompt, message, link?.UserId, "sender", options.NotAllowedMessage, cancellationToken)
                : ChannelApprovalOutcome.NotHandled;
        }

        var quotesAnother = message.ReplyToExternalMessageId is { } quoted && quoted != prompt.OutboundMessageId;
        var otherButton = reply.ButtonPromptId is { } button && button != prompt.Id;
        // A message written before the prompt was sent cannot answer it (channel timestamps are in whole seconds).
        var tooEarly = message.OccurredAt < prompt.CreatedAt.AddSeconds(-1);
        if (prompt.OutboundMessageId is null || quotesAnother || otherButton || tooEarly)
        {
            return answers
                ? await RefuseAsync(prompt, message, link.UserId, "not this prompt", options.NotThisRequestMessage, cancellationToken)
                : ChannelApprovalOutcome.NotHandled;
        }

        if (reply.Kind == ChannelApprovalReplyKind.SpokenYes)
        {
            return await RefuseAsync(prompt, message, link.UserId, "from voice", options.VoiceMessage, cancellationToken);
        }

        // While a code is awaited, six digits answer the prompt.
        var step = stepUp is null ? ChannelStepUpState.None : await stepUp.GetStateAsync(prompt, cancellationToken);
        var code = step == ChannelStepUpState.None ? null : ChannelStepUpVerifier.ReadCode(message);
        if (!answers && code is null)
        {
            var invalid = await prompts.RecordInvalidReplyAsync(prompt.TenantId, prompt.Id, message.ExternalMessageId, cancellationToken);
            if (invalid < options.MaxInvalidReplies)
            {
                // A voice note is told that it has to be written, whatever was understood from it.
                return await AnswerAsync(
                    conversation, message.IsFromVoice ? options.VoiceMessage : options.UnclearMessage, ChannelApprovalOutcome.Unclear,
                    cancellationToken);
            }

            await CloseAsync(prompt, ChannelApprovalPromptState.Superseded, null, cancellationToken);
            return await AnswerAsync(conversation, options.UseConsoleMessage, ChannelApprovalOutcome.Unclear, cancellationToken);
        }

        var approve = code is not null || reply.Kind == ChannelApprovalReplyKind.Yes;
        var pending = await coordinator.FindPendingAsync(prompt.TenantId, prompt.Channel, new AgentRunId(prompt.RootRunId), prompt.ToolCallId, cancellationToken);
        if (pending is null || pending.Target.Id.Value != prompt.TargetRunId)
        {
            await CloseAsync(prompt, ChannelApprovalPromptState.Superseded, null, cancellationToken);
            return await RefuseAsync(prompt, message, link.UserId, "call no longer pending", options.UseConsoleMessage, cancellationToken);
        }

        if (ChannelApprovalCoordinator.Hash(pending.Call.ArgumentsJson) != prompt.ArgumentsHash)
        {
            await CloseAsync(prompt, ChannelApprovalPromptState.Superseded, null, cancellationToken);
            return await RefuseAsync(prompt, message, link.UserId, "arguments changed", options.UseConsoleMessage, cancellationToken);
        }

        if ((approve && !link.MayApprove(pending.Risk == ChannelApprovalRisk.Medium))
            || !await coordinator.MayDecideAsync(pending.Target, link, cancellationToken))
        {
            return await RefuseAsync(prompt, message, link.UserId, "not allowed", options.NotAllowedMessage, cancellationToken);
        }

        if (approve && coordinator.NeedsAnotherPerson(pending.Target, link))
        {
            return await RefuseAsync(prompt, message, link.UserId, "second person", options.SecondPersonMessage, cancellationToken);
        }

        if (approve && pending.Risk == ChannelApprovalRisk.Medium)
        {
            if (stepUp is null || !await stepUp.CanStepUpAsync(prompt.TenantId, link.UserId, cancellationToken))
            {
                await CloseAsync(prompt, ChannelApprovalPromptState.Superseded, null, cancellationToken);
                return await RefuseAsync(prompt, message, link.UserId, "no authenticator", options.NeedsAuthenticatorMessage, cancellationToken);
            }

            if (code is null)
            {
                // Asking again does not restart a window that is still running.
                if (step != ChannelStepUpState.Waiting)
                {
                    await stepUp.BeginAsync(prompt, cancellationToken);
                }

                return await AnswerAsync(conversation, options.AskCodeMessage, ChannelApprovalOutcome.AwaitingCode, cancellationToken);
            }

            switch (await stepUp.VerifyAsync(prompt, link.UserId, code, message.ExternalMessageId, cancellationToken))
            {
                case ChannelStepUpResult.Accepted:
                    break;
                case ChannelStepUpResult.Duplicate:
                    return ChannelApprovalOutcome.Duplicate;
                case ChannelStepUpResult.Expired:
                    return await AnswerAsync(conversation, options.CodeExpiredMessage, ChannelApprovalOutcome.Expired, cancellationToken);
                case ChannelStepUpResult.Exhausted:
                    await CloseAsync(prompt, ChannelApprovalPromptState.Superseded, null, cancellationToken);
                    return await RefuseAsync(prompt, message, link.UserId, "too many codes", options.TooManyCodesMessage, cancellationToken);
                default:
                    return await RefuseAsync(prompt, message, link.UserId, "wrong code", options.WrongCodeMessage, cancellationToken);
            }
        }

        // Single use: only the caller that moves it out of Open goes on.
        var state = approve ? ChannelApprovalPromptState.Approved : ChannelApprovalPromptState.Rejected;
        if (!await CloseAsync(prompt, state, message.ExternalMessageId, cancellationToken))
        {
            return ChannelApprovalOutcome.Duplicate;
        }

        ToolDecisionResult result;
        try
        {
            result = await decisions.DecideAsync(
                new ToolDecision(pending.Root, prompt.ToolCallId, prompt.TenantId, link.UserId, approve)
                {
                    InputOrigin = message.InputOrigin,
                    Via = $"channel:{Safe(conversation.Channel)} prompt:{prompt.Id:N} message:{Safe(message.ExternalMessageId)}"
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await AnswerAsync(conversation, options.UnconfirmedMessage, ChannelApprovalOutcome.Failed, cancellationToken);
        }

        if (result.Status != ToolDecisionStatus.Ok)
        {
            await prompts.TryDecideAsync(prompt.TenantId, prompt.Id, state, ChannelApprovalPromptState.Superseded, null, _clock.GetUtcNow(), cancellationToken);
            return await RefuseAsync(prompt, message, link.UserId, "refused by the runtime", options.NothingDoneMessage, cancellationToken);
        }

        return await AnswerAsync(
            conversation,
            approve ? options.ApprovedMessage : options.NothingDoneMessage,
            approve ? ChannelApprovalOutcome.Approved : ChannelApprovalOutcome.Rejected,
            cancellationToken);
    }

    // A yes or no shortly after a prompt closed is answered, so it does not start a new run.
    private async Task<ChannelApprovalOutcome> ReplyToClosedAsync(
        ChannelConversationKey conversation, string senderId, ChannelApprovalReply reply, CancellationToken cancellationToken)
    {
        if (reply.Kind == ChannelApprovalReplyKind.Unclear
            || await prompts.GetLatestAsync(conversation, cancellationToken) is not { } latest
            || latest.SenderId != senderId
            || _clock.GetUtcNow() > latest.ExpiresAt.AddMinutes(options.ReplyWindowMinutes))
        {
            return ChannelApprovalOutcome.NotHandled;
        }

        return latest.State switch
        {
            ChannelApprovalPromptState.DecidedElsewhere
                => await AnswerAsync(conversation, options.DecidedElsewhereMessage, ChannelApprovalOutcome.AlreadyDecided, cancellationToken),
            ChannelApprovalPromptState.Expired
                => await AnswerAsync(conversation, options.ExpiredMessage, ChannelApprovalOutcome.Expired, cancellationToken),
            ChannelApprovalPromptState.Superseded
                => await AnswerAsync(conversation, options.UseConsoleMessage, ChannelApprovalOutcome.Refused, cancellationToken),
            _ => ChannelApprovalOutcome.NotHandled
        };
    }

    private ValueTask<bool> CloseAsync(
        ChannelApprovalPrompt prompt, ChannelApprovalPromptState next, string? inboundMessageId, CancellationToken cancellationToken)
        => prompts.TryDecideAsync(
            prompt.TenantId, prompt.Id, ChannelApprovalPromptState.Open, next, inboundMessageId, _clock.GetUtcNow(), cancellationToken);

    private async Task<ChannelApprovalOutcome> AnswerAsync(
        ChannelConversationKey conversation, string text, ChannelApprovalOutcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            await coordinator.SendAsync(conversation, text, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The confirmation is a courtesy: losing it never changes what was decided.
        }

        return outcome;
    }

    private async Task<ChannelApprovalOutcome> RefuseAsync(
        ChannelApprovalPrompt prompt, InboundChannelMessage message, string? userId, string cause, string text,
        CancellationToken cancellationToken)
    {
        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(),
                    prompt.TenantId,
                    userId,
                    prompt.ToolCallId,
                    SecurityAuditAction.ChannelApprovalRefused,
                    $"Channel {Safe(prompt.Channel)} prompt {prompt.Id:N} message {Safe(message.ExternalMessageId)}: {cause}.",
                    _clock.GetUtcNow()),
                cancellationToken);
        }

        return await AnswerAsync(prompt.Conversation, text, ChannelApprovalOutcome.Refused, cancellationToken);
    }

    // Ids of a channel go into the audit detail: no spaces or control characters, bounded.
    private static string Safe(string value)
        => new(value.Where(character => !char.IsControl(character) && !char.IsWhiteSpace(character)).Take(128).ToArray());
}
