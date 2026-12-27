using Lari.AI.Core.ChannelApprovals;

namespace Lari.AI.Runtime.ChannelApprovals;

/// <summary>Approval prompts kept in this process; a durable host registers its own store.</summary>
public sealed class InMemoryChannelApprovalPromptStore : IChannelApprovalPromptStore, IChannelApprovalPromptEraser
{
    private readonly Lock _gate = new();
    private readonly List<ChannelApprovalPrompt> _prompts = [];

    /// <inheritdoc />
    public ValueTask<(bool Opened, ChannelApprovalPrompt? Superseded)> TryOpenAsync(ChannelApprovalPrompt prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        lock (_gate)
        {
            ChannelApprovalPrompt? superseded = null;
            var index = _prompts.FindIndex(item => item.State == ChannelApprovalPromptState.Open && item.Conversation == prompt.Conversation);
            if (index >= 0)
            {
                superseded = _prompts[index] = _prompts[index] with { State = ChannelApprovalPromptState.Superseded, DecidedAt = prompt.CreatedAt };
            }

            _prompts.Add(prompt);
            return ValueTask.FromResult((true, superseded));
        }
    }

    /// <inheritdoc />
    public ValueTask<ChannelApprovalPrompt?> GetOpenAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default)
        => Last(item => item.State == ChannelApprovalPromptState.Open && item.Conversation == conversation);

    /// <inheritdoc />
    public ValueTask<ChannelApprovalPrompt?> GetLatestAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default)
        => Last(item => item.Conversation == conversation);

    /// <inheritdoc />
    public ValueTask<ChannelApprovalPrompt?> GetByDecidingMessageAsync(ChannelConversationKey conversation, string inboundMessageId, CancellationToken cancellationToken = default)
        => Last(item => item.Conversation == conversation && string.Equals(item.DecidingInboundMessageId, inboundMessageId, StringComparison.Ordinal));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByCallAsync(string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ChannelApprovalPrompt>>(_prompts
                .Where(item => item.TenantId == tenantId && item.TargetRunId == targetRunId && item.ToolCallId == toolCallId)
                .OrderBy(item => item.CreatedAt)
                .ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListOpenByCallAsync(string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ChannelApprovalPrompt>>(_prompts
                .Where(item => item.State == ChannelApprovalPromptState.Open && item.TenantId == tenantId
                    && item.TargetRunId == targetRunId && item.ToolCallId == toolCallId)
                .ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask SetOutboundMessageIdAsync(string tenantId, Guid id, string outboundMessageId, CancellationToken cancellationToken = default)
    {
        Update(tenantId, id, item => item with { OutboundMessageId = outboundMessageId });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryDecideAsync(
        string tenantId, Guid id, ChannelApprovalPromptState expected, ChannelApprovalPromptState next,
        string? inboundMessageId, DateTimeOffset at, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Update(tenantId, id, item => item.State != expected
            ? null
            : item with { State = next, DecidedAt = at, DecidingInboundMessageId = inboundMessageId ?? item.DecidingInboundMessageId }) is not null);

    /// <inheritdoc />
    public ValueTask<int> RecordInvalidReplyAsync(string tenantId, Guid id, string inboundMessageId, CancellationToken cancellationToken = default)
    {
        var updated = Update(tenantId, id, item => item.LastInvalidMessageId == inboundMessageId
            ? item
            : item with { InvalidReplies = item.InvalidReplies + 1, LastInvalidMessageId = inboundMessageId });
        return ValueTask.FromResult(updated?.InvalidReplies ?? 0);
    }

    /// <inheritdoc />
    public ValueTask<int> ExpireDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var expired = 0;
            for (var index = 0; index < _prompts.Count; index++)
            {
                if (_prompts[index].State == ChannelApprovalPromptState.Open && _prompts[index].ExpiresAt <= now)
                {
                    _prompts[index] = _prompts[index] with { State = ChannelApprovalPromptState.Expired, DecidedAt = now };
                    expired++;
                }
            }

            return ValueTask.FromResult(expired);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ChannelApprovalPrompt>>(
                _prompts.Where(item => item.TenantId == tenantId && item.ApproverUserId == userId).ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_prompts.RemoveAll(item => item.TenantId == tenantId && item.ApproverUserId == userId));
        }
    }

    private ValueTask<ChannelApprovalPrompt?> Last(Func<ChannelApprovalPrompt, bool> predicate)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_prompts.LastOrDefault(predicate));
        }
    }

    private ChannelApprovalPrompt? Update(string tenantId, Guid id, Func<ChannelApprovalPrompt, ChannelApprovalPrompt?> change)
    {
        lock (_gate)
        {
            var index = _prompts.FindIndex(item => item.Id == id && item.TenantId == tenantId);
            if (index < 0 || change(_prompts[index]) is not { } changed)
            {
                return null;
            }

            return _prompts[index] = changed;
        }
    }
}

/// <summary>Sender links kept in this process; a durable host registers its own store.</summary>
public sealed class InMemoryChannelSenderLinkStore : IChannelSenderLinkStore, IChannelSenderLinkEraser
{
    private readonly Lock _gate = new();
    private readonly List<ChannelSenderLink> _links = [];

    /// <inheritdoc />
    public ValueTask<bool> TryAddAsync(ChannelSenderLink link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        lock (_gate)
        {
            if (Active(link.TenantId, link.Channel, link.ChannelAccountId, link.SenderId) is not null)
            {
                return ValueTask.FromResult(false);
            }

            _links.Add(link);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<ChannelSenderLink?> FindActiveAsync(string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(Active(tenantId, channel, channelAccountId, senderId) is { State: ChannelSenderLinkState.Active } link
                && !(link.ValidUntil <= DateTimeOffset.UtcNow)
                ? link
                : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<ChannelSenderLink?> FindBySenderAsync(string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(Active(tenantId, channel, channelAccountId, senderId));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChannelSenderLink>> ListActiveByChannelAsync(string channel, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ChannelSenderLink>>(_links
                .Where(item => !item.Revoked && item.State == ChannelSenderLinkState.Active && item.Channel == channel)
                .ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryUpdateAsync(ChannelSenderLink link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        lock (_gate)
        {
            var index = _links.FindIndex(item => item.Id == link.Id && item.TenantId == link.TenantId
                && !item.Revoked && item.Version == link.Version);
            if (index < 0)
            {
                return ValueTask.FromResult(false);
            }

            _links[index] = link with { Version = link.Version + 1 };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChannelSenderLink>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ChannelSenderLink>>(
                _links.Where(item => item.TenantId == tenantId).OrderBy(item => item.CreatedAt).ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<ChannelSenderLink?> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var index = _links.FindIndex(item => item.Id == id && item.TenantId == tenantId && !item.Revoked);
            return ValueTask.FromResult<ChannelSenderLink?>(index < 0
                ? null
                : _links[index] = _links[index] with
                {
                    Revoked = true,
                    RevokedBy = revokedBy,
                    RevokedAt = at,
                    State = ChannelSenderLinkState.Revoked,
                    CodeHash = null,
                    Version = _links[index].Version + 1
                });
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_links.RemoveAll(item => item.TenantId == tenantId && item.UserId == userId));
        }
    }

    private ChannelSenderLink? Active(string tenantId, string channel, string channelAccountId, string senderId)
        => _links.Find(item => !item.Revoked && item.TenantId == tenantId && item.Channel == channel
            && item.ChannelAccountId == channelAccountId && (item.SenderId == senderId || item.BusinessScopedUserId == senderId));
}
