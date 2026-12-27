namespace Lari.AI.Core.ChannelApprovals;

/// <summary>A sender link store that can remove the links of one user, revoked ones included.</summary>
public interface IChannelSenderLinkEraser
{
    /// <summary>Removes the links of the user and returns how many.</summary>
    ValueTask<int> DeleteByUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>A prompt store that can list and remove the prompts offered to one user.</summary>
public interface IChannelApprovalPromptEraser
{
    /// <summary>The prompts whose approver is the user.</summary>
    ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Removes them and returns how many.</summary>
    ValueTask<int> DeleteByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}
