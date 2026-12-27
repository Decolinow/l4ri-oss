namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Limits of the image analysis tools (<c>analyze_image</c> and <c>analyze_images</c>), read from <c>Runtime:Tools:ImageAnalysis</c>.
/// Whatever the values, the tools never send more than <see cref="HardMaxImagesPerCall"/> images in one call.
/// </summary>
public sealed record ImageAnalysisToolOptions
{
    /// <summary>The ceiling of <see cref="MaxImagesPerCall"/>.</summary>
    public const int HardMaxImagesPerCall = 16;

    /// <summary>Most images one <c>analyze_images</c> call may compare. Default 6.</summary>
    public int MaxImagesPerCall { get; init; } = 6;

    /// <summary>Largest single image, in bytes. Default 3.5 MB. A host resolver or a stored attachment above it is refused.</summary>
    public long MaxImageBytes { get; init; } = ImageTools.MaxImageBytes;

    /// <summary>Largest total of all images of one call, in bytes. Default 12 MB.</summary>
    public long MaxTotalBytes { get; init; } = 12_000_000;

    /// <summary>The media types an image may have. Default JPEG, PNG, WebP and GIF.</summary>
    public IReadOnlyCollection<string> AllowedContentTypes { get; init; } = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    /// <summary>
    /// An optional operator cap on the output tokens of one vision call. <c>null</c> or 0 (the default) sends no cap, so the provider and
    /// the model use their own limit and the run budget and the vision budget gate govern the cost. A cap that cuts an answer off is
    /// lifted for the one retry.
    /// </summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>The options with every value brought into its valid range.</summary>
    public ImageAnalysisToolOptions Normalized() => this with
    {
        MaxOutputTokens = MaxOutputTokens is > 0 ? Math.Max(MaxOutputTokens.Value, 64) : null,
        MaxImagesPerCall = Math.Clamp(MaxImagesPerCall, 1, HardMaxImagesPerCall),
        MaxImageBytes = MaxImageBytes <= 0 ? ImageTools.MaxImageBytes : MaxImageBytes,
        MaxTotalBytes = MaxTotalBytes <= 0 ? 12_000_000 : Math.Max(MaxTotalBytes, MaxImageBytes <= 0 ? ImageTools.MaxImageBytes : MaxImageBytes),
        AllowedContentTypes = AllowedContentTypes is { Count: > 0 } ? AllowedContentTypes : ["image/jpeg", "image/png", "image/webp", "image/gif"]
    };
}
