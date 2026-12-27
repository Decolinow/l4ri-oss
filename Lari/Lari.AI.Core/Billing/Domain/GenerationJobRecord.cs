namespace Lari.AI.Core.Billing.Domain;

/// <summary>The state of a submitted generation job in <see cref="Ports.IGenerationJobLedger"/>.</summary>
public enum GenerationJobLedgerState
{
    /// <summary>The job was sent to the provider and its result was not fetched yet.</summary>
    Pending = 0,

    /// <summary>The result was fetched and its usage was recorded.</summary>
    Fetched = 1,

    /// <summary>The provider reported that the job failed, so no result will be fetched.</summary>
    Failed = 2,

    /// <summary>
    /// The sweep could not learn how the job ended (the provider could not be asked, or the job stayed unfinished past the limit).
    /// The job keeps its estimated cost and is never asked about again.
    /// </summary>
    Unknown = 3
}

/// <summary>
/// A generation job sent to a provider, kept in a store so the number of reference images it carried survives a restart and another
/// instance, and so a job whose result is never fetched stays visible.
/// </summary>
/// <param name="TenantId">The tenant that sent the job.</param>
/// <param name="ProviderName">The provider the job went to.</param>
/// <param name="ProviderRequestId">The provider's id of the job; with the tenant and the provider it identifies the record.</param>
/// <param name="Kind">The kind of generation: <c>image</c>, <c>video</c> or <c>avatar</c>.</param>
/// <param name="ModelId">The model the job asked for, when known.</param>
/// <param name="InputImages">Reference or input images the request carried; <see langword="null"/> when the request kind has none to count.</param>
/// <param name="SubmittedAt">When the job was sent.</param>
/// <param name="State">Whether the job is still pending, was fetched, failed, or ended unknown.</param>
/// <param name="FetchedAt">When the job was closed (fetched, failed or unknown); <see langword="null"/> while pending.</param>
/// <param name="Quantity">
/// What the request asked for, in the unit of the kind: seconds for a video or an avatar, images for an image. It is what the price
/// of a still-pending job is estimated from; <see langword="null"/> when the request did not say.
/// </param>
/// <param name="Variant">The normalized pricing variant the request asked for (resolution, audio; see <c>MediaVariants</c>), so the cost recorded when the result is fetched uses it; <see langword="null"/> when the request named none.</param>
/// <param name="ProtectedProviderData">
/// The provider data of the job handle, encrypted (never plain text); <see langword="null"/> when there was none, when the host has no
/// encryption service, or once the job is closed or the data expired.
/// </param>
/// <param name="ProviderDataIv">The initialization vector of <paramref name="ProtectedProviderData"/>.</param>
/// <param name="ExpiresAt">When the provider data expires with the job; it is dropped when the job closes or this time passes.</param>
public sealed record GenerationJobRecord(
    string TenantId,
    string ProviderName,
    string ProviderRequestId,
    string Kind,
    string? ModelId,
    int? InputImages,
    DateTimeOffset SubmittedAt,
    GenerationJobLedgerState State = GenerationJobLedgerState.Pending,
    DateTimeOffset? FetchedAt = null,
    decimal? Quantity = null,
    string? ProtectedProviderData = null,
    string? ProviderDataIv = null,
    DateTimeOffset? ExpiresAt = null,
    string? Variant = null)
{
    /// <summary>The record without its encrypted provider data, for a caller that only reports the job.</summary>
    public GenerationJobRecord WithoutProviderData() => this with { ProtectedProviderData = null, ProviderDataIv = null };

    /// <summary>The record as a reader sees it at <paramref name="now"/>: the provider data is gone once the job closed or expired.</summary>
    public GenerationJobRecord WithoutExpiredProviderData(DateTimeOffset now)
        => ProtectedProviderData is not null && (State != GenerationJobLedgerState.Pending || (ExpiresAt is { } expires && expires <= now))
            ? this with { ProtectedProviderData = null, ProviderDataIv = null }
            : this;
}
