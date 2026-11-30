namespace Lari.AI.Providers.GoogleGemini.Configuration;

/// <summary>
/// The image sizes and video resolutions the module knows, in cost order. Every cap in host policy and every tenant
/// value is compared through these ranks, so a tenant can only choose a tier at or below the host ceiling.
/// </summary>
public static class GeminiTiers
{
    /// <summary>Image sizes in ascending cost order.</summary>
    public static readonly IReadOnlyList<string> ImageSizes = ["1K", "2K", "4K"];

    /// <summary>Video resolutions in ascending cost order. 1080p and 4K are upscaled by the service and cost more.</summary>
    public static readonly IReadOnlyList<string> VideoResolutions = ["360p", "720p", "1080p", "4K"];

    /// <summary>Returns the canonical image size for <paramref name="value"/> (case-insensitive), or null.</summary>
    public static string? NormalizeImageSize(string? value)
        => ImageSizes.FirstOrDefault(size => string.Equals(size, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns the canonical video resolution for <paramref name="value"/> (case-insensitive), or null.</summary>
    public static string? NormalizeVideoResolution(string? value)
        => VideoResolutions.FirstOrDefault(tier => string.Equals(tier, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The cost rank of a canonical image size.</summary>
    public static int ImageRank(string size) => IndexOf(ImageSizes, size);

    /// <summary>The cost rank of a canonical video resolution.</summary>
    public static int VideoRank(string resolution) => IndexOf(VideoResolutions, resolution);

    /// <summary>The lower of two canonical image sizes.</summary>
    public static string LowerImageSize(string first, string second) => ImageRank(first) <= ImageRank(second) ? first : second;

    /// <summary>The lower of two canonical video resolutions.</summary>
    public static string LowerVideoResolution(string first, string second) => VideoRank(first) <= VideoRank(second) ? first : second;

    private static int IndexOf(IReadOnlyList<string> tiers, string value)
    {
        for (var index = 0; index < tiers.Count; index++)
        {
            if (string.Equals(tiers[index], value, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }
}
