namespace Lari.AI.Social.Meta.Ports;

/// <summary>
/// Official Graph API boundary for removing a Facebook Page post, a scheduled post, an unpublished post or a Reel the
/// Page owns (<c>DELETE /{version}/{post-id}</c>). It is a Facebook-specific port: the shared publishing contract has no
/// delete operation. The same call is used for every kind of object; that Graph accepts a Reel <c>video_id</c> on this
/// route is to be confirmed in the live run. Deleting a published post removes it from the Page.
/// </summary>
public interface IFacebookPostDeleteClient
{
    /// <summary>
    /// Deletes the object. <c>DELETE</c> is idempotent, so a repeated call is always safe: an object that no longer
    /// exists is reported as <see cref="FacebookPostDeleteStatus.AlreadyGone"/>, a success as
    /// <see cref="FacebookPostDeleteStatus.Deleted"/>, and anything else as <see cref="FacebookPostDeleteStatus.Failed"/>
    /// with a stable error code. A caller cancellation surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<FacebookPostDeleteResult> DeletePostAsync(
        FacebookPostDeleteRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// What to delete and under which account. When <see cref="PlatformMetadata"/> carries a selected account
/// (<c>socialAccountId</c>) the token comes from the account credential resolver for <see cref="TenantId"/>;
/// otherwise the host token of <c>MetaOptions</c> is used.
/// </summary>
/// <param name="ExternalPostId">The post id, or the Reel <c>video_id</c>, as returned by the publish.</param>
/// <param name="TenantId">The tenant that owns the selected account, when one is selected.</param>
/// <param name="PlatformMetadata">The platform metadata of the original publish; only the account key is read.</param>
public sealed record FacebookPostDeleteRequest(
    string ExternalPostId,
    string? TenantId = null,
    IReadOnlyDictionary<string, string>? PlatformMetadata = null);

/// <summary>Outcome class of a delete.</summary>
public enum FacebookPostDeleteStatus
{
    /// <summary>Graph answered <c>{"success":true}</c>: the object was removed by this call.</summary>
    Deleted,

    /// <summary>Graph answered HTTP 404: the object does not exist (any more). The desired end state holds.</summary>
    AlreadyGone,

    /// <summary>The object was not confirmed removed; see <see cref="FacebookPostDeleteResult.ErrorCode"/>.</summary>
    Failed
}

/// <summary>Result of <see cref="IFacebookPostDeleteClient.DeletePostAsync"/>.</summary>
public sealed record FacebookPostDeleteResult(
    FacebookPostDeleteStatus Status,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    bool Retryable = false)
{
    /// <summary>True when the object is gone: deleted now or already absent.</summary>
    public bool IsGone => Status is FacebookPostDeleteStatus.Deleted or FacebookPostDeleteStatus.AlreadyGone;

    /// <summary>Creates a result for an object removed by this call.</summary>
    public static FacebookPostDeleteResult Deleted() => new(FacebookPostDeleteStatus.Deleted);

    /// <summary>Creates a result for an object that did not exist any more.</summary>
    public static FacebookPostDeleteResult AlreadyGone() => new(FacebookPostDeleteStatus.AlreadyGone);

    /// <summary>Creates a failed result.</summary>
    /// <param name="errorCode">Stable failure code.</param>
    /// <param name="errorDescription">Text without credentials.</param>
    /// <param name="retryable">True when repeating the delete may succeed.</param>
    public static FacebookPostDeleteResult Failure(string errorCode, string errorDescription, bool retryable = false)
        => new(FacebookPostDeleteStatus.Failed, errorCode, errorDescription, retryable);
}
