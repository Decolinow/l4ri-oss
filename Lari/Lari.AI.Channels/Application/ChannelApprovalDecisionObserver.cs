using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Channels.Application;

/// <summary>
/// Closes the open prompt of a call that was decided somewhere else and tells the conversation. A prompt decided by reply has already left
/// <see cref="ChannelApprovalPromptState.Open"/>.
/// </summary>
public sealed class ChannelApprovalDecisionObserver(
    IChannelApprovalPromptStore prompts,
    TimeProvider? clock = null,
    IChannelOutboundSender? sender = null,
    ChannelApprovalOptions? options = null) : IToolDecisionObserver
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask OnDecidedAsync(string tenantId, AgentRunId runId, string toolCallId, CancellationToken cancellationToken = default)
    {
        foreach (var prompt in await prompts.ListOpenByCallAsync(tenantId, runId.Value, toolCallId, cancellationToken))
        {
            var closed = await prompts.TryDecideAsync(
                tenantId, prompt.Id, ChannelApprovalPromptState.Open, ChannelApprovalPromptState.DecidedElsewhere,
                null, _clock.GetUtcNow(), cancellationToken);
            if (closed && prompt.OutboundMessageId is not null && sender is not null && options is not null)
            {
                // Best effort: outside the channel's window the send fails and the next reply is told instead.
                await sender.SendAsync(
                    new OutboundChannelMessage(
                        prompt.Channel, prompt.ChannelAccountId, prompt.ExternalConversationId, options.DecidedElsewhereMessage,
                        TenantId: tenantId),
                    cancellationToken);
            }
        }
    }
}
