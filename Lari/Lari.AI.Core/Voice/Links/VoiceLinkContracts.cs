namespace Lari.AI.Core.Voice.Links;

/// <summary>A voice linked to a platform user. A recognized voice says who is probably speaking; it is never a password.</summary>
/// <param name="Id">Id of the link.</param>
/// <param name="TenantId">Tenant of the link.</param>
/// <param name="UserId">The user the voice stands for.</param>
/// <param name="PersonKey">Hash of the voice id the speech service sends; the id itself is not kept.</param>
/// <param name="LinkedAt">When the voice was linked.</param>
public sealed record VoiceLink(Guid Id, string TenantId, string UserId, string PersonKey, DateTimeOffset LinkedAt);

/// <summary>A pending code that links the voice saying it to <paramref name="UserId"/>.</summary>
/// <param name="TenantId">Tenant of the code.</param>
/// <param name="UserId">The user who asked for the code.</param>
/// <param name="CodeHash">Hash of the code.</param>
/// <param name="ExpiresAt">When the code stops working.</param>
/// <param name="Attempts">Tries counted against the code.</param>
public sealed record VoiceLinkCode(string TenantId, string UserId, string CodeHash, DateTimeOffset ExpiresAt, int Attempts);

/// <summary>Storage of voice links and their pending codes. Implementations are shared by replicas.</summary>
public interface IVoiceLinkStore
{
    /// <summary>
    /// Stores the code, replacing the pending code of the same user. False, with nothing stored, when another user of the tenant has
    /// a pending code with the same hash.
    /// </summary>
    ValueTask<bool> SaveCodeAsync(VoiceLinkCode code, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts one try against every pending code of the tenant and only then removes and returns the one with this hash, when it has not
    /// expired and has had at most <paramref name="maxAttempts"/> tries. Codes with no try left are removed.
    /// </summary>
    ValueTask<VoiceLinkCode?> RedeemCodeAsync(
        string tenantId, string codeHash, int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Stores the link, replacing any link of the same voice in the tenant.</summary>
    ValueTask SaveLinkAsync(VoiceLink link, CancellationToken cancellationToken = default);

    /// <summary>The link of the voice, or null.</summary>
    ValueTask<VoiceLink?> FindAsync(string tenantId, string personKey, CancellationToken cancellationToken = default);

    /// <summary>The voices linked to the user.</summary>
    ValueTask<IReadOnlyList<VoiceLink>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Removes a link of the user. False when the user has no link with this id.</summary>
    ValueTask<bool> DeleteAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default);
}

/// <summary>
/// A spoken "yes" to an action of medium risk. Registered by whatever asks for the confirmation, which holds the pending action, lets
/// it expire in seconds and runs it only after this call. It never stands for an approval.
/// </summary>
public interface ISpokenConfirmation
{
    /// <summary>Confirms the action waiting for this user in this session. False when nothing is waiting or it expired.</summary>
    ValueTask<bool> ConfirmAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The question the run asked, worded from the action itself and not by a model, or null when it asked none. The channel says
    /// this instead of the answer of the run.
    /// </summary>
    ValueTask<string?> QuestionAsync(
        string tenantId, string userId, string sessionId, Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Drops the waiting action: something else was said to the person, so a later yes is not about it.</summary>
    ValueTask WithdrawAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default);
}
