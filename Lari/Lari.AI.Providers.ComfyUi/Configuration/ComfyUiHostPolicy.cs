namespace Lari.AI.Providers.ComfyUi.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration. A tenant cannot change them through module parameters,
/// so a tenant can never widen what the provider is allowed to send or reach.
/// </summary>
public sealed class ComfyUiHostPolicy
{
    /// <summary>Default for <see cref="MaxTemplateBytes"/>: 65,536 bytes of UTF-8 template JSON.</summary>
    public const int DefaultMaxTemplateBytes = 65_536;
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

    /// <summary>
    /// Base URLs a client may talk to (origin plus optional path prefix). A BaseUrl that is not listed is refused by
    /// the factory. The BaseUrl the host pins in <c>Modules:comfyui-media:BaseUrl</c> is allowed implicitly.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseUrls { get; set; } = [];

    /// <summary>The <c>class_type</c> values a template may use. A template with another node is refused.</summary>
    public IReadOnlyList<string> AllowedClassTypes { get; set; } = DefaultAllowedClassTypes;

    /// <summary>
    /// Checkpoint file names a template or the <c>Checkpoint</c> parameter may use. Empty means no checkpoint is
    /// allowed. List a name only after its license is on record.
    /// </summary>
    public IReadOnlyList<string> AllowedCheckpoints { get; set; } = [];

    /// <summary>Largest size of a workflow template, in bytes of its UTF-8 JSON text. Default <see cref="DefaultMaxTemplateBytes"/>.</summary>
    public int MaxTemplateBytes { get; set; } = DefaultMaxTemplateBytes;

    /// <summary>Largest width times height of one image.</summary>
    public long MaxPixels { get; set; } = DefaultMaxPixels;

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
