using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Channels.Application;

/// <summary>A paused run a channel would like to ask about.</summary>
/// <param name="TenantId">Tenant, as the channel adapter resolved it.</param>
/// <param name="Channel">Channel name.</param>
/// <param name="ChannelAccountId">The receiving account.</param>
/// <param name="ExternalConversationId">The conversation.</param>
/// <param name="SenderId">The sender as the channel's verified transport named it, never read from message text.</param>
/// <param name="RunId">The run the channel started.</param>
/// <param name="ToolCallId">The pending call; null to take the one the run waits on.</param>
/// <param name="Buttons">Button titles of the channel; null for the configured yes and no.</param>
public sealed record ChannelApprovalOffer(
    string TenantId,
    string Channel,
    string ChannelAccountId,
    string ExternalConversationId,
    string SenderId,
    AgentRunId RunId,
    string? ToolCallId = null,
    ChannelApprovalButtons? Buttons = null);

/// <summary>Button titles of a prompt. <paramref name="Details"/> adds a third button when the console address is configured.</summary>
public sealed record ChannelApprovalButtons(string Approve, string Reject, string? Details = null);

/// <summary>A pending call that can be decided by reply, as read now.</summary>
internal sealed record PendingApproval(
    AgentRun Root, AgentRun Target, ToolCallCheckpointEntry Call, IApprovalPromptRenderer Renderer, ChannelApprovalRisk Risk);

/// <summary>
/// Asks for an approval over a channel. It answers false whenever anything is missing, and the channel then tells the person to
/// approve in the console. Nothing is sent without a configured sender.
/// </summary>
public sealed class ChannelApprovalCoordinator(
    ChannelApprovalOptions options,
    IChannelApprovalPromptStore prompts,
    IChannelSenderLinkStore links,
    IRunStore runStore,
    IEnumerable<IApprovalPromptRenderer> renderers,
    IToolRegistry? toolRegistry = null,
    IEffectiveAccessResolver? access = null,
    IChannelOutboundSender? sender = null,
    ToolApprovalOptions? approvalOptions = null,
    TimeProvider? clock = null,
    ChannelStepUpVerifier? stepUp = null,
    IRunEventBus? events = null,
    IWhatsAppRulesStore? channelRules = null,
    ISystemSettingsStore? systemSettings = null,
    IEnumerable<IApprovalPreviewSource>? previewSources = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null)
{
    private readonly ToolApprovalOptions _approvals = approvalOptions ?? new ToolApprovalOptions();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Sends the prompt when the call may be approved by reply; false to use the console message instead.</summary>
    public async Task<bool> TryOfferAsync(ChannelApprovalOffer offer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (sender is null || !await IsOnAsync(offer.TenantId, offer.Channel, cancellationToken))
        {
            return false;
        }

        var channel = ChannelSenderLink.NormalizeChannel(offer.Channel);
        var senderId = ChannelSenderLink.NormalizeSender(offer.SenderId);
        var link = await links.FindActiveAsync(offer.TenantId, channel, offer.ChannelAccountId, senderId, cancellationToken);
        if (link is null)
        {
            return false;
        }

        var waiting = await FindCallAsync(offer.TenantId, offer.RunId, offer.ToolCallId, cancellationToken);
        if (waiting is null || !await MayDecideAsync(waiting.Value.Target, link, cancellationToken))
        {
            return false;
        }

        var conversation = new ChannelConversationKey(offer.TenantId, channel, offer.ChannelAccountId, offer.ExternalConversationId);
        var pending = await FindPendingAsync(offer.TenantId, channel, offer.RunId, offer.ToolCallId, cancellationToken);
        if (pending is null
            || !link.MayApprove(pending.Risk == ChannelApprovalRisk.Medium)
            || (pending.Risk == ChannelApprovalRisk.Medium
                && (stepUp is null || !await stepUp.CanStepUpAsync(offer.TenantId, link.UserId, cancellationToken))))
        {
            return await SendConsoleNoticeAsync(conversation, waiting.Value.Call.ToolName, cancellationToken);
        }

        if (await prompts.GetOpenAsync(conversation, cancellationToken) is { OutboundMessageId: not null } open
            && open.TargetRunId == pending.Target.Id.Value
            && open.ToolCallId == pending.Call.CallId
            && open.ExpiresAt > _clock.GetUtcNow())
        {
            return true;
        }

        var culture = CultureInfo.GetCultureInfo(options.Culture);
        var rendered = systemSettings is null
            ? pending.Renderer.Render(pending.Call.ArgumentsJson, culture)
            : pending.Renderer.Render(pending.Call.ArgumentsJson, culture, TimeZoneInfo.FindSystemTimeZoneById(
                (await systemSettings.GetAsync(offer.TenantId, cancellationToken)).Presentation.TimeZone));
        if (string.IsNullOrWhiteSpace(rendered))
        {
            return false;
        }

        // What the call names by id is told by the same preview the screens use, read as the linked person; only its name is sent.
        // A previewed tool whose preview cannot be read is decided in the console.
        if (ApprovalPreviews.Handles(previewSources, pending.Call.ToolName))
        {
            var preview = await ApprovalPreviews.ReadAsync(previewSources, new ApprovalPreviewRequest(
                new ToolInvocationContext(pending.Call.CallId, pending.Call.ToolName, pending.Call.ArgumentsJson, pending.Target.Id, offer.TenantId)
                {
                    UserId = link.UserId,
                    BrandId = pending.Target.BrandId,
                    PermissionCeiling = pending.Target.PermissionCeiling
                }, pending.Target.UserId), cancellationToken);
            if (preview is null || preview.Missing || string.IsNullOrWhiteSpace(preview.Subject))
            {
                return await SendConsoleNoticeAsync(conversation, pending.Call.ToolName, cancellationToken);
            }

            rendered = $"{rendered}\n{preview.Subject.ReplaceLineEndings(" ")}";
        }

        var text = $"{rendered}\n\n{options.Footer}";
        var now = _clock.GetUtcNow();
        var expiresAt = now.AddMinutes(
            (await RulesAsync(offer.TenantId, channel, cancellationToken))?.ReplyWindowMinutes ?? options.ReplyWindowMinutes);
        if (_approvals.Timeout > TimeSpan.Zero && pending.Target.ToolCallCheckpoint?.CreatedAt is { } pausedAt
            && pausedAt + _approvals.Timeout < expiresAt)
        {
            expiresAt = pausedAt + _approvals.Timeout;
        }

        if (text.Length > options.MaxPromptLength || expiresAt <= now)
        {
            return false;
        }

        var prompt = new ChannelApprovalPrompt
        {
            Id = Guid.CreateVersion7(),
            TenantId = offer.TenantId,
            Channel = channel,
            ChannelAccountId = offer.ChannelAccountId,
            ExternalConversationId = offer.ExternalConversationId,
            SenderId = senderId,
            ApproverUserId = link.UserId,
            RootRunId = offer.RunId.Value,
            TargetRunId = pending.Target.Id.Value,
            ToolCallId = pending.Call.CallId,
            ToolName = pending.Call.ToolName,
            ArgumentsHash = Hash(pending.Call.ArgumentsJson),
            PromptHash = Hash(text),
            CreatedAt = now,
            ExpiresAt = expiresAt
        };
        var (opened, superseded) = await prompts.TryOpenAsync(prompt, cancellationToken);
        if (!opened)
        {
            return false;
        }

        if (superseded is not null)
        {
            await SendAsync(conversation, options.SupersededMessage, cancellationToken);
        }

        List<ChannelInteractiveButton> buttons =
        [
            new(ChannelApprovalReplyParser.ApproveButtonId(prompt.Id), offer.Buttons?.Approve ?? options.YesButton),
            new(ChannelApprovalReplyParser.RejectButtonId(prompt.Id), offer.Buttons?.Reject ?? options.NoButton)
        ];
        if (offer.Buttons?.Details is { } details && !string.IsNullOrWhiteSpace(options.ConsoleUrl))
        {
            buttons.Add(new(ChannelApprovalReplyParser.DetailsButtonId(prompt.Id), details));
        }

        string? outboundId = null;
        try
        {
            var result = await sender.SendAsync(
                new OutboundChannelMessage(
                    channel,
                    offer.ChannelAccountId,
                    offer.ExternalConversationId,
                    text,
                    InteractiveButtons: buttons,
                    IdempotencyKey: prompt.Id.ToString("N"),
                    TenantId: offer.TenantId),
                cancellationToken);
            outboundId = result.IsSuccess ? result.ExternalMessageId : null;
        }
        finally
        {
            if (outboundId is null)
            {
                // Not sent, or not known to be sent: it decides nothing.
                await prompts.TryDecideAsync(
                    offer.TenantId, prompt.Id, ChannelApprovalPromptState.Open, ChannelApprovalPromptState.Superseded,
                    null, _clock.GetUtcNow(), CancellationToken.None);
            }
        }

        if (outboundId is null)
        {
            return false;
        }

        await prompts.SetOutboundMessageIdAsync(offer.TenantId, prompt.Id, outboundId, cancellationToken);
        return true;
    }

    /// <summary>The call the run waits on, when it is one that may be decided by reply.</summary>
    internal async ValueTask<PendingApproval?> FindPendingAsync(
        string tenantId, string channel, AgentRunId rootRunId, string? toolCallId, CancellationToken cancellationToken)
    {
        if (toolRegistry is null
            || await FindCallAsync(tenantId, rootRunId, toolCallId, cancellationToken) is not { } waiting)
        {
            return null;
        }

        var (root, target, call) = waiting;
        var rules = await RulesAsync(tenantId, channel, cancellationToken);
        var chosen = rules is not null && rules.ToolChoices.TryGetValue(call.ToolName, out var saved)
            ? saved
            : (WhatsAppApprovalChoice?)null;
        if ((chosen is null && !options.Tools.Contains(call.ToolName, StringComparer.Ordinal))
            || chosen == WhatsAppApprovalChoice.Console
            || renderers.FirstOrDefault(renderer => renderer.ToolName == call.ToolName) is not { } found
            || await toolRegistry.GetDescriptorAsync(call.ToolName, tenantId, cancellationToken) is not { } descriptor)
        {
            return null;
        }

        var risk = ChannelApprovalRiskPolicy.Classify(descriptor, options);
        if (risk == ChannelApprovalRisk.High)
        {
            return null;
        }

        // A saved choice only applies below high, which the line above settled.
        risk = chosen switch
        {
            WhatsAppApprovalChoice.Low => ChannelApprovalRisk.Low,
            WhatsAppApprovalChoice.Medium => ChannelApprovalRisk.Medium,
            _ => risk
        };
        return new PendingApproval(root, target, call, found, risk);
    }

    /// <summary>Whether approving by reply is on: what was saved on screen for the channel, else the host's configuration.</summary>
    public async ValueTask<bool> IsOnAsync(string tenantId, string channel, CancellationToken cancellationToken = default)
        => (await RulesAsync(tenantId, channel, cancellationToken))?.ApprovalsEnabled ?? options.IsOnFor(tenantId);

    private async ValueTask<WhatsAppRules?> RulesAsync(string tenantId, string channel, CancellationToken cancellationToken)
        => channelRules is not null && ChannelSenderLink.NormalizeChannel(channel) == "whatsapp"
            ? await channelRules.GetAsync(tenantId, cancellationToken)
            : null;

    // The call the run waits on, whether or not a reply may decide it.
    private async ValueTask<(AgentRun Root, AgentRun Target, ToolCallCheckpointEntry Call)?> FindCallAsync(
        string tenantId, AgentRunId rootRunId, string? toolCallId, CancellationToken cancellationToken)
    {
        var root = await runStore.GetAsync(rootRunId, tenantId, cancellationToken);
        if (root is null || root.TenantId != tenantId)
        {
            return null;
        }

        var targetId = await DelegatedApproval.ResolveAsync(runStore, rootRunId, tenantId, toolCallId, cancellationToken);
        var target = targetId == rootRunId ? root : await runStore.GetAsync(targetId, tenantId, cancellationToken);
        if (target is not { State: AgentRunState.WaitingForApproval, ToolCallCheckpoint: { } checkpoint }
            || checkpoint.ApprovalGranted is not null
            || checkpoint.CliApprovalId is not null
            || checkpoint.CliPauseCount is not null
            || checkpoint.ApprovalTermsHash is not null
            || checkpoint.WaitingForApprovalCallId is not { } callId
            || (toolCallId is not null && toolCallId != callId)
            || checkpoint.Calls.FirstOrDefault(call => call.CallId == callId) is not { } call)
        {
            return null;
        }

        return (root, target, call);
    }

    private async ValueTask<bool> SendConsoleNoticeAsync(
        ChannelConversationKey conversation, string toolName, CancellationToken cancellationToken)
    {
        if (sender is null || string.IsNullOrWhiteSpace(options.ConsoleUrl))
        {
            return false;
        }

        var address = ConsoleAddress(toolName);
        var result = await sender.SendAsync(
            new OutboundChannelMessage(
                conversation.Channel, conversation.ChannelAccountId, conversation.ExternalConversationId,
                string.Format(CultureInfo.InvariantCulture, options.ConsoleNoticeMessage, address),
                TenantId: conversation.TenantId),
            cancellationToken);
        return result.IsSuccess;
    }

    /// <summary>Sends a link button to the console page of the prompt's call. False when no console address is configured.</summary>
    public async Task<bool> SendDetailsAsync(
        ChannelApprovalPrompt prompt, string text, string buttonTitle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (sender is null || string.IsNullOrWhiteSpace(options.ConsoleUrl))
        {
            return false;
        }

        var result = await sender.SendAsync(
            new OutboundChannelMessage(
                prompt.Channel, prompt.ChannelAccountId, prompt.ExternalConversationId, text,
                InteractiveLink: new ChannelInteractiveLink(buttonTitle, ConsoleAddress(prompt.ToolName)),
                TenantId: prompt.TenantId),
            cancellationToken);
        return result.IsSuccess;
    }

    /// <summary>
    /// The place in the run's event stream to follow from after a decision. Read it before deciding. Null without an event bus.
    /// </summary>
    public async ValueTask<long?> GetResumePointAsync(AgentRunId rootRunId, CancellationToken cancellationToken = default)
        => events is null ? null : await events.GetLastSequenceAsync(rootRunId, cancellationToken);

    /// <summary>
    /// The events of a decided run after <paramref name="resumePoint"/>, until it ends or waits for a person again, so the
    /// channel can return the resumed answer to the conversation.
    /// </summary>
    public async IAsyncEnumerable<AgentRunEvent> FollowResumedRunAsync(
        AgentRunId rootRunId, long resumePoint, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (events is null)
        {
            yield break;
        }

        await foreach (var runEvent in events.SubscribeAsync(rootRunId, resumePoint, cancellationToken))
        {
            yield return runEvent;
            if (runEvent.Type is AgentRunEventType.ApprovalRequested or AgentRunEventType.UserQuestionAsked
                or AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled)
            {
                yield break;
            }
        }
    }

    private string ConsoleAddress(string toolName)
    {
        var path = options.ConsolePaths.TryGetValue(toolName, out var own) ? own : "approvals";
        return $"{options.ConsoleUrl!.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    /// <summary>
    /// Whether the linked user, with the access they have now, may decide the run: the one who asked (as the user or as the linked
    /// sender) or a holder of <c>lari.runs.manage_all</c>.
    /// </summary>
    internal async ValueTask<bool> MayDecideAsync(AgentRun run, ChannelSenderLink link, CancellationToken cancellationToken)
    {
        if (access is null || await access.ResolveAsync(link.TenantId, link.UserId, cancellationToken) is not { } effective)
        {
            return false;
        }

        if (IsRequester(run, link)) return true;
        if (!effective.Permissions.Contains(LariPermissions.RunsManageAll, StringComparer.OrdinalIgnoreCase)) return false;
        // Another person's call is approved or rejected only by who reaches what it belongs to.
        return await ApprovalAccess.MayReadWorkAsync(accessChecks, run.TenantId, link.UserId, run.UserId,
                run.BrandId ?? run.ToolCallCheckpoint?.BrandId, null, cancellationToken)
            && (run.ToolCallCheckpoint?.WaitingForApprovalCallId is not { } callId
                || await ApprovalAccess.MayApproveAsync(accessChecks, run, callId, link.UserId, null, cancellationToken));
    }

    /// <summary>Whether the linked person is the one who asked. A channel run is owned by the sender id itself.</summary>
    internal static bool IsRequester(AgentRun run, ChannelSenderLink link)
        => string.Equals(run.UserId, link.UserId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(run.UserId) && ChannelSenderLink.NormalizeSender(run.UserId) == link.SenderId);

    /// <summary>
    /// The second-person rule for an approval by reply. The one who asked cannot approve, and neither can a link that they made
    /// themselves, which would let them approve through another account.
    /// </summary>
    internal bool NeedsAnotherPerson(AgentRun run, ChannelSenderLink link)
        => _approvals.RequiresSecondPerson(run.TenantId)
            && (IsRequester(run, link) || string.Equals(run.UserId, link.CreatedBy, StringComparison.OrdinalIgnoreCase));

    /// <summary>Sends a plain text to a conversation, outside the outbox.</summary>
    public async Task SendAsync(ChannelConversationKey conversation, string text, CancellationToken cancellationToken)
    {
        if (sender is null)
        {
            return;
        }

        await sender.SendAsync(
            new OutboundChannelMessage(
                conversation.Channel, conversation.ChannelAccountId, conversation.ExternalConversationId, text,
                TenantId: conversation.TenantId),
            cancellationToken);
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
