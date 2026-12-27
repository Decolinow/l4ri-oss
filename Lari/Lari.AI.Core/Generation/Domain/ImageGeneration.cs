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

    /// <summary>
    /// The random seed to generate with, so the same prompt can be repeated or varied on purpose; <c>null</c> lets the provider
    /// pick one. A provider that cannot take a seed ignores it; one that can returns the seed it used in <see cref="GeneratedImage.Seed"/>.
    /// </summary>
    public long? Seed { get; init; }

    /// <summary>What the image must not show; <c>null</c> says none. A provider that cannot take a negative prompt ignores it, like <see cref="Seed"/>.</summary>
    public string? NegativePrompt { get; init; }

    /// <summary>
    /// Sampler steps for this request; <c>null</c> keeps the provider's configuration. A provider that cannot take it ignores it, like
    /// <see cref="Seed"/>; one that can refuses a value beyond the limits of the host or that it has no way to apply.
    /// </summary>
    public int? Steps { get; init; }

    /// <summary>Guidance scale (<c>cfg</c>) for this request, with the rules of <see cref="Steps"/>.</summary>
    public double? Cfg { get; init; }

    /// <summary>Sampler name for this request, with the rules of <see cref="Steps"/>.</summary>
    public string? Sampler { get; init; }

    /// <summary>
    /// The resolution the caller asks for (<c>1K</c>, <c>2K</c>, <c>4K</c>, <c>1080p</c>); <c>null</c> says none. Billing reads it as the pricing variant of the call
    /// (see <c>MediaVariants</c>); a provider that can render at a chosen resolution takes it from here.
    /// </summary>
    public string? Resolution { get; init; }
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
/// <param name="Resolution">The resolution the caller asks for (<c>1K</c>, <c>2K</c>, ...); billing reads it as the pricing variant; <c>null</c> says none.</param>
public sealed record ImageEditRequest(
    string Prompt,
    byte[] Image,
    string ContentType,
    string? Mask = null,
    int Count = 1,
    string? Quality = null,
    string? OutputFormat = null,
    string? Resolution = null);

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
    /// <summary>The random seed the provider generated this image with, when it reported it; null when unknown.</summary>
    public long? Seed { get; init; }

    /// <summary>
    /// The parameters the provider generated this image with, when it reports them (a local ComfyUI server does); <c>null</c> when it does
    /// not. It lets the caller store how an image was made, and repeat or compare it.
    /// </summary>
    public ImageGenerationParameters? Parameters { get; init; }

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
    string? ModelId = null)
{
    /// <summary>Notes the provider wants the caller to see, for example that the nearest supported aspect ratio was used.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>How long the provider's hardware worked on these images, without the wait in its queue; <c>null</c> when it does not say.</summary>
    public TimeSpan? ComputeDuration { get; init; }
}

/// <summary>An adapter (a LoRA) a generation applied: its file name and strengths, as they were in the submitted workflow.</summary>
/// <param name="Name">The adapter file name, for example <c>lari/&lt;hash&gt;.safetensors</c>.</param>
/// <param name="ModelStrength">How strongly it changes the diffusion model.</param>
/// <param name="ClipStrength">How strongly it changes the text encoder; <c>null</c> when the workflow applies it to the model only.</param>
public sealed record AppliedImageAdapter(string Name, double ModelStrength, double? ClipStrength = null);

/// <summary>
/// How one image was generated, as the provider submitted it. Every value is read from what was actually sent, not from the request,
/// so a default the provider filled in, or a value the workflow fixes itself, shows as it ran. A value the workflow does not have is <c>null</c>.
/// </summary>
public sealed record ImageGenerationParameters
{
    /// <summary>Sampler steps.</summary>
    public int? Steps { get; init; }

    /// <summary>Guidance scale (<c>cfg</c>).</summary>
    public double? Cfg { get; init; }

    /// <summary>The sampler name (for example <c>euler</c>).</summary>
    public string? Sampler { get; init; }

    /// <summary>The scheduler: the <c>scheduler</c> input of the sampler, or the scheduler node of the workflow when it has one.</summary>
    public string? Scheduler { get; init; }

    /// <summary>The id of the workflow template the operator configured, or a fingerprint of it when the operator named none.</summary>
    public string? WorkflowTemplateId { get; init; }

    /// <summary>The SHA-256 of the workflow graph that was submitted, as lower-case hex.</summary>
    public string? WorkflowSha256 { get; init; }

    /// <summary>The adapters applied, in the order of the workflow; empty when none.</summary>
    public IReadOnlyList<AppliedImageAdapter> Adapters { get; init; } = [];

    /// <summary>The negative prompt that was sent, after any default of the provider; <c>null</c> when none was.</summary>
    public string? NegativePrompt { get; init; }

    /// <summary>
    /// Whether the negative prompt can influence the image. <c>false</c> when none was sent, when the workflow has no place for it, and
    /// when the workflow runs without guidance (a distilled model such as FLUX.2 klein at <c>cfg</c> 1 has no negative branch), so a negative
    /// that was asked for and is ignored shows here and in the warnings of the result, never silently.
    /// </summary>
    public bool NegativePromptApplied { get; init; }
}
