using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Domain;

namespace Lari.AI.Social.TikTok.Ports;

/// <summary>
/// Official TikTok Content Posting API boundary (<c>FILE_UPLOAD</c> source
/// type). The video is read from a stream and sent in chunks, so its size does not
/// bound the memory of a publish. No browser automation or scraping is used.
/// </summary>
public interface ITikTokClient
{
    /// <summary>Publishes one video with the Content Posting API.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="video">The video stream, read sequentially.</param>
    /// <param name="videoLength">Length of the video in bytes.</param>
    /// <param name="videoContentType">Content type of the video.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result carrying the TikTok publish id, or a classified failure.</returns>
    Task<PublishResult> PublishVideoAsync(
        PublishableContent content,
        Stream video,
        long videoLength,
        string videoContentType,
        string idempotencyKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Asks TikTok which privacy levels and limits the creator account allows. Returns null when the query could
    /// not be completed; the init request is then the authority. The query shares the publish rate limit.
    /// </summary>
    Task<TikTokCreatorInfo?> QueryCreatorInfoAsync(PublishableContent content, CancellationToken cancellationToken);
}
