namespace Lari.AI.Providers.ComfyUi.Configuration;

/// <summary>Settings of one <c>comfyui-media</c> client, built from the module parameters of a tenant.</summary>
public sealed class ComfyUiOptions
{
    /// <summary>Name of the module whose parameters build these options, <c>comfyui-media</c>.</summary>
    public const string ModuleName = "comfyui-media";
    /// <summary>Provider name, <c>comfyui</c>.</summary>
    public const string ProviderName = "comfyui";
    /// <summary>Default for <see cref="MaxDownloadBytes"/>: 25,000,000 bytes.</summary>
    public const long DefaultMaxDownloadBytes = 25_000_000;

    /// <summary>Default sizes of the aspect ratios a request can ask for. Other ratios are refused, never approximated.</summary>
    public static readonly IReadOnlyDictionary<string, (int Width, int Height)> DefaultAspectRatioSizes =
        new Dictionary<string, (int, int)>(StringComparer.Ordinal)
        {
            ["1:1"] = (1024, 1024),
            ["16:9"] = (1344, 768),
            ["9:16"] = (768, 1344)
        };

    /// <summary>Base URL of the ComfyUI server or of the reverse proxy in front of it. Set by the host operator only.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// The tenant or scope that owns the jobs of this client. Its fingerprint is stored in each durable handle, so a
    /// client of another scope refuses that handle. The factory fills it from the runtime-supplied <c>TenantId</c> and
    /// otherwise derives it from the credentials and the template. ComfyUI requires each remote <c>prompt_id</c> to be a UUID.
    /// </summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>Bearer token the reverse proxy expects. Never logged and never part of an exception message.</summary>
    public string AuthToken { get; set; } = string.Empty;

    /// <summary>Operator-approved workflow in the ComfyUI API format, with typed placeholders.</summary>
    public string WorkflowTemplate { get; set; } = string.Empty;

    /// <summary>Optional img2img workflow with typed reference and denoise placeholders.</summary>
    public string ImageToImageWorkflowTemplate { get; set; } = string.Empty;

    /// <summary>Strength for the optional img2img workflow; ComfyUI requires a value from 0 through 1.</summary>
    public double ImageToImageDenoise { get; set; } = 0.45;

    /// <summary>Checkpoint file name substituted for the checkpoint placeholder; it must be on the host allowlist.</summary>
    public string Checkpoint { get; set; } = string.Empty;

    /// <summary>Default image width in pixels when the request names no aspect ratio. Default 1024; the template check requires a multiple of 8 from 64 to 4096.</summary>
    public int Width { get; set; } = 1024;
    /// <summary>Default image height in pixels when the request names no aspect ratio. Default 1024; the template check requires a multiple of 8 from 64 to 4096.</summary>
    public int Height { get; set; } = 1024;
    /// <summary>Sampler steps substituted for the steps placeholder. Default 20; a rendered value must be from 1 to 150.</summary>
    public int Steps { get; set; } = 20;
    /// <summary>Guidance scale substituted for the cfg placeholder. Default 7.0; a rendered value must be from 0 to 30.</summary>
    public double Cfg { get; set; } = 7.0;
    /// <summary>Sampler name substituted for the sampler placeholder. Default <c>euler</c>; the rendered name must match the sampler name pattern of the template check (1 to 40 letters, digits, <c>_</c>, <c>+</c>, <c>.</c> or <c>-</c>).</summary>
    public string Sampler { get; set; } = "euler";

    /// <summary>Text substituted for the negative placeholder.</summary>
    public string NegativePrompt { get; set; } = string.Empty;

    /// <summary>Total deadline of one job, from the wait for a free slot to the last downloaded byte.</summary>
    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>Time between two history checks.</summary>
    public double PollIntervalSeconds { get; set; } = 1.5;

    /// <summary>Timeout of one HTTP call other than the download.</summary>
    public int RequestTimeoutSeconds { get; set; } = 30;

    /// <summary>Pending plus running jobs at which a new job is refused without being queued.</summary>
    public int MaxQueueDepth { get; set; } = 5;

    /// <summary>
    /// Largest image the client downloads, in bytes. Default <see cref="DefaultMaxDownloadBytes"/>; the factory and the client
    /// cap it at <see cref="ComfyUiHostPolicy.MaxDownloadBytes"/>, so a tenant value can only lower the host limit.
    /// </summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;

    /// <summary>
    /// Jobs of this tenant allowed in flight against one ComfyUI host. It can only lower the host limit
    /// (<see cref="ComfyUiHostPolicy.MaxConcurrency"/>), never raise it.
    /// </summary>
    public int MaxConcurrency { get; set; } = 1;

    /// <summary>Sizes by aspect ratio, for example <c>16:9=1344x768</c>; replaces the defaults when set.</summary>
    public IReadOnlyDictionary<string, (int Width, int Height)> AspectRatioSizes { get; set; } = DefaultAspectRatioSizes;
}
