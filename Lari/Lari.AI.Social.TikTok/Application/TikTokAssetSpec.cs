using Lari.AI.Social.Domain;

namespace Lari.AI.Social.TikTok.Application;

/// <summary>
/// Validates a <see cref="PublishableContent"/> against what TikTok's
/// Content Posting API actually requires, checked against what this
/// codebase can actually observe today. <see cref="PublishableContent" />
/// does not carry width/height/duration metadata, so aspect-ratio and duration
/// cannot be validated here yet. What is checked: exactly one video
/// attachment and a caption within TikTok's title-length limit.
/// </summary>
public static class TikTokAssetSpec
{
    /// <summary>Per TikTok's Content Posting API documentation for <c>post_info.title</c>.</summary>
    public const int MaxCaptionLength = 2200;

    /// <summary>Checks the parts of a post this project can observe: exactly one media key and a caption within <see cref="MaxCaptionLength"/>.</summary>
    /// <param name="content">The content to check.</param>
    /// <returns>An English problem description, or <c>null</c> when the content passes.</returns>
    public static string? Validate(PublishableContent content)
    {
        if (content.MediaStorageKeys.Count != 1)
        {
            return content.MediaStorageKeys.Count == 0
                ? "A TikTok post requires exactly one video attachment; none was provided."
                : $"A TikTok post requires exactly one video attachment; {content.MediaStorageKeys.Count} were provided.";
        }

        if (content.Caption.Length > MaxCaptionLength)
        {
            return $"The caption is {content.Caption.Length} characters; TikTok allows at most {MaxCaptionLength}.";
        }

        return null;
    }

    /// <summary>Checks that the stored asset is a video (content type starting with <c>video/</c>, case-insensitive).</summary>
    /// <param name="contentType">The content type recorded for the stored object.</param>
    /// <returns>An English problem description, or <c>null</c> when it is a video.</returns>
    public static string? ValidateContentType(string contentType)
        => contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The attached asset has content type '{contentType}'; TikTok requires a video file.";
}
