using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// Validates a <see cref="PublishableContent"/> against what the Instagram
/// Graph API Content Publishing endpoint actually requires, checked against
/// what this codebase can actually observe today — the same scope
/// limitation as <c>TikTokAssetSpec</c>/<c>YouTubeAssetSpec</c>:
/// <see cref="PublishableContent" /> carries no width/height/duration metadata, so
/// aspect-ratio checks (feed 1:1/4:5, Reels 9:16) cannot be validated here
/// yet. What is checked: one media attachment or a carousel of 2–20 media
/// attachments, supported image/video content types, and the caption limit.
/// </summary>
public static class InstagramAssetSpec
{
    /// <summary>Per Instagram's Content Publishing API documentation for the caption field.</summary>
    public const int MaxCaptionLength = 2200;

    /// <summary>Instagram's maximum number of items in one carousel.</summary>
    public const int MaxCarouselItems = 20;

    /// <summary>Checks the post shape this project can observe: one media key or 2–20 carousel keys and a caption within <see cref="MaxCaptionLength"/>.</summary>
    /// <param name="content">The content to check.</param>
    /// <returns>An English problem description, or <c>null</c> when the content passes.</returns>
    public static string? Validate(PublishableContent content)
    {
        if (content.MediaStorageKeys.Count == 0)
        {
            return "An Instagram post requires one media attachment or a carousel of 2–20 attachments; none was provided.";
        }

        if (content.MediaStorageKeys.Count > MaxCarouselItems)
        {
            return $"An Instagram carousel supports at most {MaxCarouselItems} media attachments; {content.MediaStorageKeys.Count} were provided.";
        }

        if (content.Caption.Length > MaxCaptionLength)
        {
            return $"The caption is {content.Caption.Length} characters; Instagram allows at most {MaxCaptionLength}.";
        }

        return null;
    }

    /// <summary>Returns whether the content type is a video, or <c>null</c> when it is neither an image nor a video type.</summary>
    public static bool? ClassifyContentType(string contentType)
    {
        if (contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    /// <summary>Checks whether an image MIME type is accepted by Instagram's Content Publishing API.</summary>
    public static bool IsSupportedImageContentType(string contentType)
        => contentType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase);
}
