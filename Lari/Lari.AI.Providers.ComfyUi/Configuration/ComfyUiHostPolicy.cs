namespace Lari.AI.Providers.ComfyUi.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration. A tenant cannot change them through module parameters,
/// so a tenant can never widen what the provider is allowed to send or reach.
/// </summary>
public sealed class ComfyUiHostPolicy
{
    /// <summary>Default for <see cref="MaxTemplateBytes"/>: 65,536 bytes of UTF-8 template JSON.</summary>
    public const int DefaultMaxTemplateBytes = 65_536;
    /// <summary>Default for <see cref="MaxFinalPixels"/>: 4,194,304 pixels (4 Mpx) for the final image of a job.</summary>
    public const long DefaultMaxFinalPixels = 4_194_304;
    /// <summary>Default for <see cref="MaxPixels"/>: 2,097,152 pixels (2 Mpx) for one image.</summary>
    public const long DefaultMaxPixels = 2_097_152;
    /// <summary>Fixed ceiling of the width and of the height of an image, 4096 pixels. Not configurable; also applied to reference images.</summary>
    public const int MaxSideCeiling = 4096;
    /// <summary>Fixed ceiling of the sampler <c>steps</c> of one job, 150. Not configurable.</summary>
    public const int MaxStepsCeiling = 150;
    /// <summary>Fixed ceiling of the <c>cfg</c> (guidance scale) value, 30. Not configurable.</summary>
    public const double MaxCfgCeiling = 30;
    /// <summary>Default for <see cref="MaxImageCount"/>: 4 images per request.</summary>
    public const int DefaultMaxImageCount = 4;
    /// <summary>Default for <see cref="MaxSamplerNodes"/>: 4 nodes.</summary>
    public const int DefaultMaxSamplerNodes = 4;
    /// <summary>Default for <see cref="MaxSaveNodes"/>: 4 nodes.</summary>
    public const int DefaultMaxSaveNodes = 4;
    /// <summary>Default for <see cref="MaxLatentNodes"/>: 4 nodes.</summary>
    public const int DefaultMaxLatentNodes = 4;
    /// <summary>Default for <see cref="MaxTotalSteps"/>: 300 sampler steps per job.</summary>
    public const int DefaultMaxTotalSteps = 300;
    /// <summary>Default for <see cref="MaxTimeoutSeconds"/>: 1800 seconds (30 minutes).</summary>
    public const int DefaultMaxTimeoutSeconds = 1800;
    /// <summary>Default for <see cref="MaxConcurrency"/>: 4 jobs in flight per ComfyUI host.</summary>
    public const int DefaultMaxConcurrency = 4;
    /// <summary>Default for <see cref="MaxQueueDepth"/>: 100 pending plus running jobs.</summary>
    public const int DefaultMaxQueueDepth = 100;
    /// <summary>Default for <see cref="MaxDownloadBytes"/>: 100,000,000 bytes.</summary>
    public const long DefaultMaxDownloadBytes = 100_000_000;
    /// <summary>
    /// Default for <see cref="MaxReferenceBytes"/>: 20,000,000 bytes. It is also the upper bound of the configured value, which
    /// can only be lowered.
    /// </summary>
    public const long DefaultMaxReferenceBytes = 20_000_000;
    /// <summary>
    /// Default for <see cref="MaxReferencePixels"/>: 16,777,216 pixels. It is also the upper bound of the configured value, which
    /// can only be lowered.
    /// </summary>
    public const long DefaultMaxReferencePixels = 16_777_216;

    /// <summary>Node types a template may use when the host does not list its own.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedClassTypes =
    [
        "CheckpointLoaderSimple",
        "CLIPTextEncode",
        "EmptyLatentImage",
        "EmptySD3LatentImage",
        "LoadImage",
        "ImageScale",
        "LoraLoader",
        "VAEEncode",
        "KSampler",
        "VAEDecode",
        "SaveImage"
    ];

    /// <summary>Name of the opt-in class type preset for UNET graphs with a custom sampler pipeline (FLUX.2 klein).</summary>
    public const string Flux2UnetPreset = "flux2-unet";

    /// <summary>
    /// The node types a FLUX.2 style graph needs on top of <see cref="DefaultAllowedClassTypes"/>: separate diffusion model,
    /// text encoder and VAE loaders, a guider, a scheduler, a noise source and the custom sampler, and the model-only LoRA
    /// loader the persona adapter uses. They are never allowed by default; a host opts in with the
    /// <see cref="Flux2UnetPreset"/> preset (<see cref="AllowClassTypePreset"/>, or <c>AllowedClassTypePresets</c> in
    /// configuration). Allowing the loader classes does not allow any file: the model files stay checked against
    /// <see cref="AllowedDiffusionModels"/>, <see cref="AllowedTextEncoders"/>, <see cref="AllowedVaes"/> and <see cref="AllowedLoras"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> Flux2UnetClassTypes =
    [
        "UNETLoader",
        "CLIPLoader",
        "VAELoader",
        "CFGGuider",
        "Flux2Scheduler",
        "KSamplerSelect",
        "RandomNoise",
        "EmptyFlux2LatentImage",
        "SamplerCustomAdvanced",
        "LoraLoaderModelOnly"
    ];

    /// <summary>Name of the opt-in class type preset for inpainting and several references (<see cref="ImageEditingClassTypes"/>).</summary>
    public const string ImageEditingPreset = "image-editing";

    /// <summary>The node types the mask and two-reference graphs need on top of <see cref="DefaultAllowedClassTypes"/>.</summary>
    public static readonly IReadOnlyList<string> ImageEditingClassTypes = ["LoadImageMask", "SetLatentNoiseMask", "ImageBlend"];

    /// <summary>Name of the opt-in class type preset for Wan 2.2 image-to-video graphs (<see cref="WanVideoClassTypes"/>).</summary>
    public const string WanVideoPreset = "wan-video";

    /// <summary>The node types a Wan 2.2 image-to-video graph needs on top of <see cref="DefaultAllowedClassTypes"/>.</summary>
    public static readonly IReadOnlyList<string> WanVideoClassTypes =
    [
        "UNETLoader",
        "CLIPLoader",
        "VAELoader",
        "ModelSamplingSD3",
        "Wan22ImageToVideoLatent",
        "VAEDecodeTiled",
        "CreateVideo",
        "SaveVideo"
    ];

    /// <summary>Name of the opt-in class type preset for FLUX.2 graphs that condition on a reference image (<see cref="Flux2ReferenceClassTypes"/>).</summary>
    public const string Flux2ReferencePreset = "flux2-reference";

    /// <summary>The node types a FLUX.2 reference-latent graph needs on top of <see cref="DefaultAllowedClassTypes"/>.</summary>
    public static readonly IReadOnlyList<string> Flux2ReferenceClassTypes =
    [
        .. Flux2UnetClassTypes,
        "LoadImage",
        "ImageScale",
        "ImageScaleToTotalPixels",
        "VAEEncode",
        "ReferenceLatent",
        "ConditioningZeroOut"
    ];

    /// <summary>Name of the opt-in class type preset for Z-Image text-to-image graphs (<see cref="ZImageClassTypes"/>).</summary>
    public const string ZImagePreset = "z-image";

    /// <summary>The node types a Z-Image graph needs on top of <see cref="DefaultAllowedClassTypes"/>.</summary>
    public static readonly IReadOnlyList<string> ZImageClassTypes =
    [
        "UNETLoader",
        "CLIPLoader",
        "VAELoader",
        "ModelSamplingAuraFlow",
        "ConditioningZeroOut",
        "EmptySD3LatentImage"
    ];

    /// <summary>
    /// Inputs a placeholder may fill besides its built-in ones, as <c>ClassType.input</c> by placeholder name without braces
    /// (<c>seed</c>, <c>width</c>, <c>height</c>, <c>checkpoint</c>, <c>count</c>, <c>steps</c>, <c>cfg</c>, <c>sampler</c> or
    /// <c>denoise</c>). It is how a model family whose graph keeps a value in another node is configured. Empty by default.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> PlaceholderTargets { get; set; }
        = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    /// <summary>
    /// Base URLs a client may talk to (origin plus optional path prefix). A BaseUrl that is not listed is refused by
    /// the factory. The BaseUrl the host pins in <c>Modules:comfyui-media:BaseUrl</c> is allowed implicitly.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseUrls { get; set; } = [];

    /// <summary>
    /// Exact host names (for example <c>comfyui.media.svc</c>) to which plain http is allowed although the name is
    /// not private by itself. Off by default (empty). No wildcard, IP literal, port or URL; a name still needs a matching
    /// <see cref="AllowedBaseUrls"/> entry, and every connection to a listed name is refused unless all the addresses it
    /// resolves to are loopback or private. Read from <c>PrivateHostNames</c>.
    /// </summary>
    public IReadOnlyList<string> PrivateHostNames { get; set; } = [];

    /// <summary>The <c>class_type</c> values a template may use. A template with another node is refused.</summary>
    public IReadOnlyList<string> AllowedClassTypes { get; set; } = DefaultAllowedClassTypes;

    /// <summary>
    /// Adds the node types of a named preset (<see cref="Flux2UnetPreset"/> or <see cref="ImageEditingPreset"/>) to <see cref="AllowedClassTypes"/>, keeping the
    /// types already listed. An unknown name throws, so a typo cannot silently leave a template refused or a list open.
    /// </summary>
    /// <param name="preset">The preset name, matched case-sensitively.</param>
    public void AllowClassTypePreset(string preset)
    {
        var classTypes = preset switch
        {
            Flux2UnetPreset => Flux2UnetClassTypes,
            ImageEditingPreset => ImageEditingClassTypes,
            WanVideoPreset => WanVideoClassTypes,
            Flux2ReferencePreset => Flux2ReferenceClassTypes,
            ZImagePreset => ZImageClassTypes,
            _ => throw new ArgumentException(
                $"Unknown ComfyUI class type preset '{preset}'. Known presets: {Flux2UnetPreset}, {ImageEditingPreset}, {WanVideoPreset}, {Flux2ReferencePreset}, {ZImagePreset}.", nameof(preset))
        };
        AllowedClassTypes = [.. AllowedClassTypes.Concat(classTypes).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Checkpoint file names a template or the <c>Checkpoint</c> parameter may use. Empty means no checkpoint is
    /// allowed. List a name only after its license is on record.
    /// </summary>
    public IReadOnlyList<string> AllowedCheckpoints { get; set; } = [];

    /// <summary>Diffusion model filenames allowed for <c>unet_name</c> and <c>model_name</c> inputs. Empty means none.</summary>
    public IReadOnlyList<string> AllowedDiffusionModels { get; set; } = [];

    /// <summary>Text encoder filenames allowed for <c>clip_name</c> inputs. Empty means none.</summary>
    public IReadOnlyList<string> AllowedTextEncoders { get; set; } = [];

    /// <summary>VAE filenames allowed for <c>vae_name</c> inputs. Empty means none.</summary>
    public IReadOnlyList<string> AllowedVaes { get; set; } = [];

    /// <summary>LoRA filenames allowed in tenant workflow templates. Provider-managed persona LoRAs are inserted separately.</summary>
    public IReadOnlyList<string> AllowedLoras { get; set; } = [];

    /// <summary>Largest size of a workflow template, in bytes of its UTF-8 JSON text. Default <see cref="DefaultMaxTemplateBytes"/>.</summary>
    public int MaxTemplateBytes { get; set; } = DefaultMaxTemplateBytes;

    /// <summary>
    /// Largest width times height of an image the model generates (the size of an empty latent node). A job that upscales in
    /// a second stage ends at a larger size, which <see cref="MaxFinalPixels"/> limits.
    /// </summary>
    public long MaxPixels { get; set; } = DefaultMaxPixels;

    /// <summary>
    /// Largest width times height of the final image of a job (a size node after the generation, such as an image scale).
    /// Default <see cref="DefaultMaxFinalPixels"/>, so a 1 Mpx generation can be upscaled to 4 Mpx without raising
    /// <see cref="MaxPixels"/>.
    /// </summary>
    public long MaxFinalPixels { get; set; } = DefaultMaxFinalPixels;

    /// <summary>
    /// Width and height must be a multiple of this many pixels. Default 8, the least ComfyUI needs; use 16 or 64 for a model
    /// that wants a coarser grid. A value that is not a multiple of 8 is rounded up to one.
    /// </summary>
    public int SideMultiple { get; set; } = 8;

    /// <summary>Largest number of images of one request.</summary>
    public int MaxImageCount { get; set; } = DefaultMaxImageCount;

    /// <summary>Largest number of sampler nodes (nodes with a <c>steps</c> input or a <c>KSampler</c> class) of a template.</summary>
    public int MaxSamplerNodes { get; set; } = DefaultMaxSamplerNodes;

    /// <summary>Largest number of save nodes (class types starting with <c>Save</c>) of a template.</summary>
    public int MaxSaveNodes { get; set; } = DefaultMaxSaveNodes;

    /// <summary>Largest number of latent size nodes (nodes with a <c>width</c>, <c>height</c> or <c>batch_size</c> input) of a template.</summary>
    public int MaxLatentNodes { get; set; } = DefaultMaxLatentNodes;

    /// <summary>
    /// Largest sum of the sampler <c>steps</c> of one rendered job. The total pixels of a job (the sum of width times
    /// height times batch size over the latent nodes) may not exceed <see cref="MaxPixels"/> times <see cref="MaxImageCount"/>.
    /// </summary>
    public int MaxTotalSteps { get; set; } = DefaultMaxTotalSteps;

    /// <summary>Ceiling of the <c>TimeoutSeconds</c> a tenant can ask for. A tenant value can only lower it.</summary>
    public int MaxTimeoutSeconds { get; set; } = DefaultMaxTimeoutSeconds;

    /// <summary>
    /// Jobs of this process allowed in flight against one ComfyUI host, across all tenants: the size of the host
    /// semaphore. It is also the ceiling of the <c>MaxConcurrency</c> a tenant can ask for, which limits that tenant's
    /// own jobs against the host and can only lower the host limit.
    /// </summary>
    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    /// <summary>Ceiling of the <c>MaxQueueDepth</c> a tenant can ask for. A tenant value can only lower it.</summary>
    public int MaxQueueDepth { get; set; } = DefaultMaxQueueDepth;

    /// <summary>Ceiling of the <c>MaxDownloadBytes</c> a tenant can ask for. A tenant value can only lower it.</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;

    /// <summary>Largest materialized reference image accepted for img2img.</summary>
    public long MaxReferenceBytes { get; set; } = DefaultMaxReferenceBytes;

    /// <summary>Largest pixel count accepted for a reference image before it is uploaded.</summary>
    public long MaxReferencePixels { get; set; } = DefaultMaxReferencePixels;

    /// <summary>
    /// Lets cancellation call <c>POST /interrupt</c> for a job that <c>GET /queue</c> shows as running. Off until the
    /// interrupt behaviour is confirmed on the real server; removal of a pending job is always on.
    /// </summary>
    public bool AllowInterrupt { get; set; }
}
