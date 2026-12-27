using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>A decided run whose further events carry the answer for the conversation.</summary>
/// <param name="RootRunId">The run that goes on.</param>
/// <param name="Events">The events after the decision.</param>
/// <param name="Rejected">The call was refused, and the sender was already told so.</param>
public sealed record WhatsAppResumedRun(
    AgentRunId RootRunId, Func<CancellationToken, IAsyncEnumerable<AgentRunEvent>> Events, bool Rejected = false);

/// <summary>What an inbound message did: a handled one must not start a run.</summary>
public sealed record WhatsAppApprovalReply(bool Handled, WhatsAppResumedRun? Resumed = null);

/// <summary>
/// Approving over WhatsApp: three reply buttons inside the 24-hour window. No template is sent outside it, so a prompt is only
/// made while the person is writing; a tap of a template's <see cref="TemplateButtonPayload"/> button decides nothing. Every
/// collaborator is optional: without <c>AddLariChannelApprovals</c> it does nothing.
/// </summary>
public sealed class WhatsAppApprovalBridge(
    ChannelApprovalOptions? options = null,
    ChannelApprovalCoordinator? coordinator = null,
    ChannelApprovalReplyHandler? replies = null,
    IChannelApprovalPromptStore? prompts = null,
    TimeProvider? clock = null)
{
    /// <summary>Payload of the quick-reply button of a template that asks the person to look at a pending request.</summary>
    public const string TemplateButtonPayload = "Ver pedido";

    private const string DetailsButton = "Ver detalhes";
    private const string DetailsMessage = "Veja o pedido completo no console.";
    private const string LateMessage = "Essa resposta chegou tarde e não foi usada. Responda de novo.";

    // A redelivered old webhook must not decide.
    private static readonly TimeSpan MaxReplyAge = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Sends the prompt of a paused run; false when the usual approval message should go instead.</summary>
    public async Task<bool> TryOfferAsync(
        ChannelConversation conversation, string senderId, AgentRunId runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (coordinator is null)
        {
            return false;
        }

        try
        {
            return await coordinator.TryOfferAsync(
                new ChannelApprovalOffer(
                    conversation.TenantId, WhatsAppInboxWorker.ChannelName, conversation.ChannelAccountId,
                    conversation.ExternalConversationId, senderId, runId,
                    Buttons: new ChannelApprovalButtons("Aprovar", "Recusar", DetailsButton)),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A failed prompt must not run the agent again: the console message goes instead.
            return false;
        }
    }

    /// <summary>Takes a message of a verified webhook before it starts a run.</summary>
    public async Task<WhatsAppApprovalReply> TryHandleAsync(
        InboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (options is null || coordinator is null || replies is null || prompts is null
            || !await coordinator.IsOnAsync(message.TenantId, WhatsAppInboxWorker.ChannelName, cancellationToken))
        {
            return new(Handled: false);
        }

        var conversation = new ChannelConversationKey(
            message.TenantId, WhatsAppInboxWorker.ChannelName, message.ChannelAccountId, message.ExternalConversationId);
        var open = await prompts.GetOpenAsync(conversation, cancellationToken);
        var button = ChannelApprovalReplyParser.TappedButtonId(message);
        var isApprover = open is not null && ChannelSenderLink.NormalizeSender(message.SenderId) == open.SenderId;

        if (button is not null && button.StartsWith("det:", StringComparison.Ordinal))
        {
            if (isApprover && button == ChannelApprovalReplyParser.DetailsButtonId(open!.Id))
            {
                await coordinator.SendDetailsAsync(open, DetailsMessage, DetailsButton, cancellationToken);
            }

            return new(Handled: true);
        }

        if (button == TemplateButtonPayload && isApprover)
        {
            await coordinator.SendDetailsAsync(open!, DetailsMessage, DetailsButton, cancellationToken);
            return new(Handled: true);
        }

        var reply = ChannelApprovalReplyParser.Parse(message, options);
        var decides = reply.Kind != ChannelApprovalReplyKind.Unclear;
        if (open is not null && (decides || ChannelStepUpVerifier.ReadCode(message) is not null))
        {
            // A tapped button always quotes the message it belongs to.
            var unquoted = reply.ButtonPromptId is not null && message.ReplyToExternalMessageId is null;
            if (unquoted || _clock.GetUtcNow() - message.OccurredAt > MaxReplyAge)
            {
                if (isApprover)
                {
                    await coordinator.SendAsync(
                        conversation, unquoted ? options.NotThisRequestMessage : LateMessage, cancellationToken);
                }

                return new(Handled: true);
            }
        }

        var resumePoint = open is null
            ? null
            : await coordinator.GetResumePointAsync(new AgentRunId(open.RootRunId), cancellationToken);
        var outcome = await replies.TryHandleAsync(message, cancellationToken);
        if (outcome == ChannelApprovalOutcome.NotHandled)
        {
            return new(Handled: false);
        }

        if (outcome is not (ChannelApprovalOutcome.Approved or ChannelApprovalOutcome.Rejected)
            || open is null
            || resumePoint is not { } after)
        {
            return new(Handled: true);
        }

        var root = new AgentRunId(open.RootRunId);
        return new(true, new WhatsAppResumedRun(
            root, token => coordinator.FollowResumedRunAsync(root, after, token), outcome == ChannelApprovalOutcome.Rejected));
    }
}
