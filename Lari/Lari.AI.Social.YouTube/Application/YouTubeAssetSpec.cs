using Lari.AI.Social.Domain;

namespace Lari.AI.Social.YouTube.Application;

/// <summary>
/// Validates a <see cref="PublishableContent"/> against what the YouTube
/// Data API actually requires, checked against what this codebase can
/// actually observe today — the same scope limitation as
/// <c>TikTokAssetSpec</c>: <see cref="PublishableContent" /> carries no width/height/
/// duration metadata, so long-form (16:9) vs. Shorts (9:16) cannot be
/// validated here yet. What is checked: exactly one video attachment and a description
/// within YouTube's documented limit.
/// </summary>
public static class YouTubeAssetSpec
{
    /// <summary>Per the YouTube Data API's documented <c>snippet.description</c> limit.</summary>
    public const int MaxDescriptionLength = 5_000;

    /// <summary>Per the YouTube Data API's documented <c>snippet.title</c> limit.</summary>
    public const int MaxTitleLength = 100;

    /// <summary>Checks the parts of an upload this project can observe: exactly one media key and a caption within <see cref="MaxDescriptionLength"/>.</summary>
    /// <param name="content">The content to check.</param>
    /// <returns>An English problem description, or <c>null</c> when the content passes.</returns>
    public static string? Validate(PublishableContent content)
    {
        if (content.MediaStorageKeys.Count != 1)
        {
            return content.MediaStorageKeys.Count == 0
                ? "A YouTube upload requires exactly one video attachment; none was provided."
                : $"A YouTube upload requires exactly one video attachment; {content.MediaStorageKeys.Count} were provided.";
        }

        if (content.Caption.Length > MaxDescriptionLength)
        {
            return $"The description is {content.Caption.Length} characters; YouTube allows at most {MaxDescriptionLength}.";
        }

        return null;
    }

    /// <summary>Checks that the stored asset is a video (content type starting with <c>video/</c>, case-insensitive).</summary>
    /// <param name="contentType">The content type recorded for the stored object.</param>
    /// <returns>An English problem description, or <c>null</c> when it is a video.</returns>
    public static string? ValidateContentType(string contentType)
        => contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The attached asset has content type '{contentType}'; YouTube requires a video file.";

    /// <summary>
    /// Derives a title from the caption's first line, since
    /// <see cref="PublishableContent"/> carries a single caption rather than
    /// a separate title/description pair. The full caption is still used as
    /// <c>snippet.description</c> — nothing is discarded.
    /// </summary>
    public static string DeriveTitle(string caption)
    {
        var firstLine = caption.Split('\n', 2)[0].Trim();
        return firstLine.Length <= MaxTitleLength ? firstLine : firstLine[..MaxTitleLength];
    }
}
