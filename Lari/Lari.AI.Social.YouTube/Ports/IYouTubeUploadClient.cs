using Lari.AI.Social.Domain;

namespace Lari.AI.Social.YouTube.Ports;

/// <summary>
/// Official YouTube Data API v3 boundary (<c>videos.insert</c> via the
/// resumable upload protocol). No browser automation or scraping is used.
/// </summary>
public interface IYouTubeUploadClient
{
    /// <summary>Uploads one video.</summary>
    /// <param name="content">The content whose caption and metadata describe the video.</param>
    /// <param name="video">The video stream.</param>
    /// <param name="videoLength">Length of the video in bytes.</param>
    /// <param name="videoContentType">Content type of the video.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the upload.</param>
    /// <returns>A success result with the YouTube video id, or a classified failure.</returns>
    Task<PublishResult> UploadVideoAsync(
        PublishableContent content,
        Stream video,
        long videoLength,
        string videoContentType,
        string idempotencyKey,
        CancellationToken cancellationToken);
}
