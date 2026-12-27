using System.Text.Json.Serialization;

namespace Lari.AI.Core.ChannelApprovals;

/// <summary>Where a channel approval prompt stands. Only <see cref="Open"/> can be decided.</summary>
public enum ChannelApprovalPromptState
{
    /// <summary>Waiting for the reply.</summary>
    Open,
    /// <summary>Approved by a reply.</summary>
    Approved,
    /// <summary>Rejected by a reply.</summary>
    Rejected,
    /// <summary>The reply window ended.</summary>
    Expired,
    /// <summary>Replaced or given up; the decision stays in the console.</summary>
    Superseded,
    /// <summary>Decided outside the channel.</summary>
    DecidedElsewhere
}

/// <summary>The conversation a prompt was sent to.</summary>
public sealed record ChannelConversationKey(string TenantId, string Channel, string ChannelAccountId, string ExternalConversationId);

/// <summary>One approval asked for over a channel. It holds hashes of the arguments and of the text, never the text itself.</summary>
public sealed record ChannelApprovalPrompt
{
    /// <summary>Id of the prompt; the buttons carry it.</summary>
    public required Guid Id { get; init; }
    /// <summary>Tenant of the run.</summary>
    public required string TenantId { get; init; }
    /// <summary>Channel name.</summary>
    public required string Channel { get; init; }
    /// <summary>The account of the channel that sent it.</summary>
    public required string ChannelAccountId { get; init; }
    /// <summary>The conversation it was sent to.</summary>
    public required string ExternalConversationId { get; init; }
    /// <summary>The sender the prompt was offered to; only this sender decides.</summary>
    public required string SenderId { get; init; }
    /// <summary>The LARI user linked to the sender when the prompt was sent.</summary>
    public required string ApproverUserId { get; init; }
    /// <summary>The run the channel started.</summary>
    public required Guid RootRunId { get; init; }
    /// <summary>The run that holds the pending call (a delegated child, or the root).</summary>
    public required Guid TargetRunId { get; init; }
    /// <summary>The pending call.</summary>
    public required string ToolCallId { get; init; }
    /// <summary>The tool of the call.</summary>
    public required string ToolName { get; init; }
    /// <summary>SHA-256 of the arguments when the prompt was sent.</summary>
    public required string ArgumentsHash { get; init; }
    /// <summary>SHA-256 of the text that was sent.</summary>
    public required string PromptHash { get; init; }
    /// <summary>Id the channel gave the sent message; null until the send succeeded, and a prompt without it is not decided.</summary>
    public string? OutboundMessageId { get; init; }
    /// <summary>Where it stands.</summary>
    public ChannelApprovalPromptState State { get; init; } = ChannelApprovalPromptState.Open;
    /// <summary>Replies that were neither yes nor no.</summary>
    public int InvalidReplies { get; init; }
    /// <summary>The last of those replies, so a redelivery is not counted twice.</summary>
    public string? LastInvalidMessageId { get; init; }
    /// <summary>When it was opened.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
    /// <summary>When the reply window ends.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>When it left <see cref="ChannelApprovalPromptState.Open"/>.</summary>
    public DateTimeOffset? DecidedAt { get; init; }
    /// <summary>The inbound message that decided it.</summary>
    public string? DecidingInboundMessageId { get; init; }

    /// <summary>The conversation of the prompt.</summary>
    public ChannelConversationKey Conversation => new(TenantId, Channel, ChannelAccountId, ExternalConversationId);
}

/// <summary>Where a sender link stands. Only <see cref="Active"/> speaks for the user.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChannelSenderLinkState>))]
public enum ChannelSenderLinkState
{
    /// <summary>Proven, or made on a channel that needs no proof.</summary>
    Active,
    /// <summary>Authorized by an administrator; the person has not yet sent the code from the number.</summary>
    AwaitingConfirmation,
    /// <summary>Stopped for a while by an administrator.</summary>
    Paused,
    /// <summary>Ended for good; the link stays as history.</summary>
    Revoked
}

/// <summary>An explicit link, made by an administrator, between a channel sender and a LARI user.</summary>
public sealed record ChannelSenderLink
{
    /// <summary>Id of the link.</summary>
    public required Guid Id { get; init; }
    /// <summary>Tenant of the link.</summary>
    public required string TenantId { get; init; }
    /// <summary>Channel name.</summary>
    public required string Channel { get; init; }
    /// <summary>The account of the channel.</summary>
    public required string ChannelAccountId { get; init; }
    /// <summary>The sender as the channel names it (for example a phone number).</summary>
    public required string SenderId { get; init; }
    /// <summary>The LARI user the sender is.</summary>
    public required string UserId { get; init; }
    /// <summary>The administrator who made the link.</summary>
    public required string CreatedBy { get; init; }
    /// <summary>When it was made.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
    /// <summary>True once revoked; a revoked link decides nothing.</summary>
    public bool Revoked { get; init; }
    /// <summary>Who revoked it.</summary>
    public string? RevokedBy { get; init; }
    /// <summary>When it was revoked.</summary>
    public DateTimeOffset? RevokedAt { get; init; }
    /// <summary>Where it stands; a revoked link also has <see cref="Revoked"/>.</summary>
    public ChannelSenderLinkState State { get; init; } = ChannelSenderLinkState.Active;
    /// <summary>Counts the changes, so two writers cannot overwrite each other.</summary>
    public long Version { get; init; }
    /// <summary>The business-scoped id the channel gave with the confirmation; it names the sender when the phone is absent.</summary>
    public string? BusinessScopedUserId { get; init; }
    /// <summary>The brand the person chose to work on over the channel; null when none. The host checks it is still theirs.</summary>
    public string? ActiveBrandId { get; init; }
    /// <summary>Hash of the pending confirmation code; null when there is none. The code itself is never kept.</summary>
    [JsonIgnore]
    public string? CodeHash { get; init; }
    /// <summary>When the pending code stops working.</summary>
    public DateTimeOffset? CodeExpiresAt { get; init; }
    /// <summary>Wrong codes received for the pending code.</summary>
    public int CodeAttempts { get; init; }
    /// <summary>When the person confirmed the number.</summary>
    public DateTimeOffset? ConfirmedAt { get; init; }
    /// <summary>The inbound message that confirmed it, so a redelivery is not answered twice.</summary>
    public string? ConfirmingMessageId { get; init; }
    /// <summary>The sentence the person was shown and accepted by sending the code.</summary>
    public string? ConsentText { get; init; }
    /// <summary>The last time the sender wrote.</summary>
    public DateTimeOffset? LastSeenAt { get; init; }
    /// <summary>When the person was told the link will end for lack of use.</summary>
    public DateTimeOffset? InactivityWarnedAt { get; init; }
    /// <summary>Whether the number may talk to Lari.</summary>
    public bool CanConverse { get; init; } = true;
    /// <summary>Whether notices go to the number.</summary>
    public bool CanReceiveNotices { get; init; } = true;
    /// <summary>Whether the number may approve low-risk actions.</summary>
    public bool CanApproveLow { get; init; } = true;
    /// <summary>Whether the number may approve medium-risk actions, which also ask for the authenticator.</summary>
    public bool CanApproveMedium { get; init; } = true;
    /// <summary>After this the link speaks for nobody; null has no end.</summary>
    public DateTimeOffset? ValidUntil { get; init; }

    /// <summary>Whether the number may approve an action of low risk, or of medium risk when <paramref name="medium"/>.</summary>
    public bool MayApprove(bool medium) => medium ? CanApproveMedium : CanApproveLow;

    /// <summary>Whether a link on the channel only works after the person proves they hold the number.</summary>
    public static bool RequiresProof(string channel) => NormalizeChannel(channel) == "whatsapp";

    /// <summary>A sender id fit for audit and logs: at most the country and area codes and the last four digits.</summary>
    public static string Mask(string senderId)
    {
        var value = NormalizeSender(senderId);
        var last = value.Length > 4 ? value[^4..] : string.Empty;
        return value.Length >= 12 && value.StartsWith("55", StringComparison.Ordinal) && value.All(char.IsAsciiDigit)
            ? $"+55 {value[2..4]} •••• {last}"
            : $"•••• {last}";
    }

    /// <summary>The one spelling of a channel name, used by every writer and reader of links and prompts.</summary>
    public static string NormalizeChannel(string channel) => channel.Trim().ToLowerInvariant();

    /// <summary>The one spelling of a sender id: trimmed, without the leading plus of a phone number.</summary>
    public static string NormalizeSender(string senderId) => senderId.Trim().TrimStart('+');
}

/// <summary>Keeps the approval prompts. Every change of state is atomic.</summary>
public interface IChannelApprovalPromptStore
{
    /// <summary>
    /// Opens a prompt, first marking the open one of the same conversation as superseded. <c>Opened</c> is false when another
    /// prompt was opened at the same time.
    /// </summary>
    ValueTask<(bool Opened, ChannelApprovalPrompt? Superseded)> TryOpenAsync(ChannelApprovalPrompt prompt, CancellationToken cancellationToken = default);

    /// <summary>The open prompt of the conversation, or null.</summary>
    ValueTask<ChannelApprovalPrompt?> GetOpenAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default);

    /// <summary>The newest prompt of the conversation in any state, or null.</summary>
    ValueTask<ChannelApprovalPrompt?> GetLatestAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default);

    /// <summary>The prompt an inbound message already decided, or null.</summary>
    ValueTask<ChannelApprovalPrompt?> GetByDecidingMessageAsync(ChannelConversationKey conversation, string inboundMessageId, CancellationToken cancellationToken = default);

    /// <summary>Every prompt of one call, whatever its state, oldest first: where the request was sent.</summary>
    ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByCallAsync(string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ChannelApprovalPrompt>>([]);

    /// <summary>The open prompts about one pending call.</summary>
    ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListOpenByCallAsync(string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default);

    /// <summary>Records the id of the sent message.</summary>
    ValueTask SetOutboundMessageIdAsync(string tenantId, Guid id, string outboundMessageId, CancellationToken cancellationToken = default);

    /// <summary>Moves the prompt from <paramref name="expected"/> to <paramref name="next"/>; false when it was not in <paramref name="expected"/>.</summary>
    ValueTask<bool> TryDecideAsync(
        string tenantId, Guid id, ChannelApprovalPromptState expected, ChannelApprovalPromptState next,
        string? inboundMessageId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Counts a reply that was neither yes nor no and returns the count; the same message counts once.</summary>
    ValueTask<int> RecordInvalidReplyAsync(string tenantId, Guid id, string inboundMessageId, CancellationToken cancellationToken = default);

    /// <summary>Marks the open prompts past their window as expired and returns how many.</summary>
    ValueTask<int> ExpireDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>What a person is told about their link.</summary>
public enum ChannelLinkNoticeKind
{
    /// <summary>An administrator authorized the number; the person has to confirm it.</summary>
    Authorized,
    /// <summary>The link will end soon for lack of use.</summary>
    ExpiringForInactivity,
    /// <summary>An administrator registered the number; it works at once.</summary>
    Registered
}

/// <summary>A notice about a link. It never carries the code or the whole number.</summary>
public sealed record ChannelLinkNotification(
    string TenantId, string UserId, string Email, string DisplayName, string MaskedNumber, ChannelLinkNoticeKind Kind);

/// <summary>Delivers notices about links, for example by email. A host registers one; without it nothing is sent.</summary>
public interface IChannelLinkNotifier
{
    /// <summary>Sends the notice.</summary>
    Task SendAsync(ChannelLinkNotification notification, CancellationToken cancellationToken = default);
}

/// <summary>The code a person sends from the number to prove they hold it.</summary>
/// <param name="Code">Six digits, shown once.</param>
/// <param name="Message">The whole text to send.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="ConsentText">What sending the code accepts.</param>
/// <param name="OpenChatUrl">A <c>wa.me</c> link with the text filled in; null when the business number is not configured.</param>
public sealed record ChannelLinkCode(string Code, string Message, DateTimeOffset ExpiresAt, string ConsentText, string? OpenChatUrl);

/// <summary>What the console does with links that need proof of possession.</summary>
public interface IChannelLinkVerification
{
    /// <summary>
    /// Authorizes a number for a user, ending the user's other links on the same account. Null when the number is not valid or
    /// already belongs to a link.
    /// </summary>
    Task<ChannelSenderLink?> AuthorizeAsync(
        string tenantId, string channel, string channelAccountId, string senderId, string userId, string createdBy,
        CancellationToken cancellationToken = default);

    /// <summary>A new code for the user's own link that awaits confirmation, replacing the previous one; null when there is none.</summary>
    Task<ChannelLinkCode?> CreateCodeAsync(string tenantId, Guid linkId, string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the pending code and tells the person again to confirm. The new code is made by the person, so an administrator
    /// never sees one. Null when the link does not await confirmation.
    /// </summary>
    Task<ChannelSenderLink?> RestartConfirmationAsync(
        string tenantId, Guid linkId, string by, CancellationToken cancellationToken = default);

    /// <summary>Pauses an active link, or resumes a paused one; null when the link is not in the other state.</summary>
    Task<ChannelSenderLink?> SetPausedAsync(
        string tenantId, Guid linkId, bool paused, string by, CancellationToken cancellationToken = default);
}

/// <summary>Whether a person can give the second proof of a medium-risk approval.</summary>
public interface IChannelStepUpAvailability
{
    /// <summary>True when the user has an authenticator the channel can check.</summary>
    ValueTask<bool> CanStepUpAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps the links between channel senders and users. There is at most one link not revoked per sender of an account.</summary>
public interface IChannelSenderLinkStore
{
    /// <summary>Adds the link; false when the sender already has an active one.</summary>
    ValueTask<bool> TryAddAsync(ChannelSenderLink link, CancellationToken cancellationToken = default);

    /// <summary>The link of a sender, by sender id or business-scoped id, that is not revoked, in any state; or null.</summary>
    ValueTask<ChannelSenderLink?> FindBySenderAsync(string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default);

    /// <summary>The active links of a channel, of every tenant.</summary>
    ValueTask<IReadOnlyList<ChannelSenderLink>> ListActiveByChannelAsync(string channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the link when it is not revoked and still has the version of <paramref name="link"/>, adding one to the stored
    /// version; false when another writer got there first.
    /// </summary>
    ValueTask<bool> TryUpdateAsync(ChannelSenderLink link, CancellationToken cancellationToken = default);

    /// <summary>The active link of a sender, by sender id or business-scoped id, or null.</summary>
    ValueTask<ChannelSenderLink?> FindActiveAsync(string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default);

    /// <summary>Every link of the tenant, revoked ones included, oldest first.</summary>
    ValueTask<IReadOnlyList<ChannelSenderLink>> ListAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Revokes an active link and returns it, or null when there is none with that id in the tenant.</summary>
    ValueTask<ChannelSenderLink?> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default);
}
