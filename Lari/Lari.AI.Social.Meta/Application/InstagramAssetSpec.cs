using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// Validates a <see cref="PublishableContent"/> against what the Instagram
/// Graph API Content Publishing endpoint actually requires, checked against
/// what this codebase can actually observe today — the same scope
/// limitation as <c>TikTokAssetSpec</c>/<c>YouTubeAssetSpec</c>:
/// <see cref="PublishableContent" /> carries no width/height/duration metadata, so
/// aspect-ratio checks (feed 1:1/4:5, Reels 9:16) cannot be validated here
/// yet. What is checked: exactly one media attachment, its content type is
/// an image or a video (not both mixed), and the caption is within
/// Instagram's documented limit.
/// </summary>
public static class InstagramAssetSpec
{
    /// <summary>Per Instagram's Content Publishing API documentation for the caption field.</summary>
    public const int MaxCaptionLength = 2200;

    /// <summary>Checks the parts of a post this project can observe: exactly one media key and a caption within <see cref="MaxCaptionLength"/>.</summary>
    /// <param name="content">The content to check.</param>
    /// <returns>An English problem description, or <c>null</c> when the content passes.</returns>
    public static string? Validate(PublishableContent content)
    {
        if (content.MediaStorageKeys.Count != 1)
        {
            return content.MediaStorageKeys.Count == 0
                ? "An Instagram post requires exactly one media attachment; none was provided."
                : $"An Instagram post requires exactly one media attachment; {content.MediaStorageKeys.Count} were provided.";
        }

        if (content.Caption.Length > MaxCaptionLength)
        {
            return $"The caption is {content.Caption.Length} characters; Instagram allows at most {MaxCaptionLength}.";
        }

        return null;
    }

    /// <summary>Returns whether the content type is a video, or <c>null</c> when it is neither a supported image nor video type.</summary>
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
}
