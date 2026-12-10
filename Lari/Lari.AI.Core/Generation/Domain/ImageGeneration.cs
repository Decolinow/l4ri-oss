namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// A text-to-image or reference-conditioned image-editing request. When
/// <see cref="References"/> is non-empty, providers that support image-to-
/// image/multi-image conditioning use them (e.g. for brand-character
/// consistency); providers without that capability must reject the request
/// rather than silently ignoring the references.
/// </summary>
public sealed record ImageGenerationRequest(
    string Prompt,
    IReadOnlyList<ReferenceAsset> References,
    string? AspectRatio = null,
    int Count = 1,
    string? Quality = null,
    string? OutputFormat = null,
    IReadOnlyList<ImageModelAdapter>? ModelAdapters = null)
{
    /// <summary>
    /// The image model this one request must run with, instead of the model the client is configured with; <c>null</c> keeps
    /// the configured model. A provider that does not support a per-request model must refuse it, never ignore it. The caller
    /// decides whether the model is allowed (a policy allow-list); the provider only checks that it is a usable model id.
    /// </summary>
    public string? ModelId { get; init; }
}

/// <summary>A trained image-model adapter that a compatible local image provider can apply to a generation request.</summary>
public sealed record ImageModelAdapter(
    string ModelId,
    double ModelStrength = 1.0,
    double ClipStrength = 1.0);

/// <summary>
/// A request to edit an existing image.
/// </summary>
/// <param name="Prompt">Description of the edit.</param>
/// <param name="Image">The image bytes.</param>
/// <param name="ContentType">Media type of the image.</param>
/// <param name="Mask">Mask that marks the area to edit; <c>null</c> for none.</param>
/// <param name="Count">Number of results to produce. Default 1.</param>
/// <param name="Quality">Provider-specific quality setting; <c>null</c> for the provider default.</param>
/// <param name="OutputFormat">Output image format; <c>null</c> for the provider default.</param>
public sealed record ImageEditRequest(
    string Prompt,
    byte[] Image,
    string ContentType,
    string? Mask = null,
    int Count = 1,
    string? Quality = null,
    string? OutputFormat = null);

/// <summary>One generated image returned by a provider before persistence.</summary>
public sealed record GeneratedImage(
    byte[] Content,
    string ContentType,
    string? RevisedPrompt = null,
    string? ProviderRequestId = null,
    string? SafetyResult = null,
    string? Watermark = null,
    GenerationUsage? Usage = null,
    // The pixel size of the image, when the provider reported it or the client read it from the image header; null when unknown.
    // A price per megapixel needs both: an image without a size leaves the call unpriced.
    int? Width = null,
    int? Height = null)
{
    /// <summary>This image with its size read from its header (<see cref="ImageDimensions"/>) when it has none; unchanged when it is unreadable.</summary>
    public GeneratedImage WithDimensionsFromContent()
        => Width is > 0 && Height is > 0 || ImageDimensions.TryRead(Content) is not { } size ? this : this with { Width = size.Width, Height = size.Height };
}

/// <summary>
/// The images a provider produced.
/// </summary>
/// <param name="Images">The generated images.</param>
/// <param name="ProviderName">Name of the provider that produced them.</param>
/// <param name="ModelId">Model used; <c>null</c> when the provider does not say.</param>
public sealed record ImageGenerationResult(
    IReadOnlyList<GeneratedImage> Images,
    string ProviderName,
    string? ModelId = null);
