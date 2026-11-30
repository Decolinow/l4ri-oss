using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the ComfyUI provider (<see cref="AddComfyUi"/>).</summary>
public static class ComfyUiServiceExtensions
{
    /// <summary>Name of the module, <c>comfyui-media</c>.</summary>
    public const string ModuleName = ComfyUiOptions.ModuleName;
    /// <summary>Name of the named <see cref="HttpClient"/> the client uses. It has an infinite client timeout (the client applies its own deadlines) and never follows redirects.</summary>
    public const string HttpClientName = "lari-comfyui-media";

    /// <summary>Host configuration section of the rules only the operator sets.</summary>
    public const string HostPolicySection = "Lari:Providers:ComfyUi";

    /// <summary>
    /// Registers the <c>comfyui-media</c> module: its descriptor, the host policy read from configuration and the image
    /// factory that the tenant-aware image provider resolves per tenant. The host policy lives under
    /// <c>Lari:Providers:ComfyUi</c> (<c>AllowedBaseUrls</c>, <c>AllowedClassTypes</c>, <c>AllowedCheckpoints</c>,
    /// <c>MaxTemplateBytes</c>, <c>MaxPixels</c>, <c>MaxImageCount</c>, <c>MaxSamplerNodes</c>, <c>MaxSaveNodes</c>,
    /// <c>MaxLatentNodes</c>, <c>MaxTotalSteps</c>, <c>MaxTimeoutSeconds</c>, <c>MaxConcurrency</c>, <c>MaxQueueDepth</c>,
    /// <c>MaxDownloadBytes</c>, <c>MaxReferenceBytes</c>, <c>MaxReferencePixels</c>, <c>AllowInterrupt</c>);
    /// lists are comma-separated or indexed children. The BaseUrl pinned in <c>Modules:comfyui-media:BaseUrl</c> is allowed implicitly.
    /// </summary>
    public static IServiceCollection AddComfyUi(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "ComfyUI (local image generation)")
        {
            Parameters =
            [
                new ModuleParameterDefinition("BaseUrl", "Base URL", "ComfyUI server or proxy URL; must be on the host allowlist", IsRequired: true, IsSecret: false) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("AuthToken", "Auth token", "Bearer token of the reverse proxy in front of ComfyUI", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("WorkflowTemplate", "Workflow template", "ComfyUI API-format workflow with typed placeholders", IsRequired: true, IsSecret: false),
                Parameter("ImageToImageWorkflowTemplate", "Img2img workflow template", "Optional workflow with LoadImage, VAEEncode, KSampler and typed reference/denoise placeholders", null),
                Parameter("ImageToImageDenoise", "Img2img denoise", "Strength from 0 to 1 for the img2img workflow", "0.45") with { Type = ModuleParameterType.Decimal, Min = 0, Max = 1 },
                Parameter("Checkpoint", "Checkpoint", "Checkpoint file name for the checkpoint placeholder; must be on the host allowlist", null),
                Parameter("Width", "Width", "Default image width, a multiple of 8", "1024") with { Type = ModuleParameterType.Int, Min = 8, Unit = "pixels" },
                Parameter("Height", "Height", "Default image height, a multiple of 8", "1024") with { Type = ModuleParameterType.Int, Min = 8, Unit = "pixels" },
                Parameter("Steps", "Steps", "Sampler steps", "20") with { Type = ModuleParameterType.Int, Min = 1, Max = 150 },
                Parameter("Cfg", "Cfg", "Guidance scale", "7") with { Type = ModuleParameterType.Decimal, Min = 0, Max = 30 },
                Parameter("Sampler", "Sampler", "Sampler name", "euler"),
                Parameter("NegativePrompt", "Negative prompt", "Text for the negative placeholder", null),
                Parameter("AspectRatioSizes", "Aspect ratio sizes", "Sizes by ratio, for example 16:9=1344x768,9:16=768x1344,1:1=1024x1024", "16:9=1344x768,9:16=768x1344,1:1=1024x1024"),
                Parameter("TimeoutSeconds", "Timeout", "Deadline of one job, in seconds", "180") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("PollIntervalSeconds", "Poll interval", "Seconds between history checks (1 to 2)", "1.5") with { Type = ModuleParameterType.Decimal, Min = 1, Max = 2 },
                Parameter("MaxQueueDepth", "Max queue depth", "Jobs in the ComfyUI queue at which a new job is refused", "5") with { Type = ModuleParameterType.Int, Min = 1 },
                Parameter("MaxDownloadBytes", "Max download bytes", "Largest image downloaded, in bytes", "25000000") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                Parameter("MaxConcurrency", "Max concurrency", "Jobs of this process in flight against one host", "1") with { Type = ModuleParameterType.Int, Min = 1 }
            ]
        });
        services.AddOptions<ComfyUiHostPolicy>().Configure<IConfiguration>(Configure);
        services.AddSingleton<ComfyUiConcurrencyGate>();
        // Redirects are never followed: the download URL is built from the BaseUrl and nothing else.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IImageGenerationClientFactory, ComfyUiImageGenerationClientFactory>();
        return services;
    }

    private static void Configure(ComfyUiHostPolicy policy, IConfiguration configuration)
    {
        var section = configuration.GetSection(HostPolicySection);
        var urls = ReadList(section["AllowedBaseUrls"], section.GetSection("AllowedBaseUrls")).ToList();
        if (configuration["Modules:comfyui-media:BaseUrl"] is { Length: > 0 } pinned)
        {
            urls.Add(pinned);
        }

        policy.AllowedBaseUrls = urls;
        if (ReadList(section["AllowedClassTypes"], section.GetSection("AllowedClassTypes")).ToArray() is { Length: > 0 } classes)
        {
            policy.AllowedClassTypes = classes;
        }

        policy.AllowedCheckpoints = ReadList(section["AllowedCheckpoints"], section.GetSection("AllowedCheckpoints")).ToArray();
        policy.MaxTemplateBytes = Positive(section["MaxTemplateBytes"], policy.MaxTemplateBytes);
        policy.MaxPixels = Positive(section["MaxPixels"], policy.MaxPixels);
        policy.MaxImageCount = Positive(section["MaxImageCount"], policy.MaxImageCount);
        policy.AllowInterrupt = bool.TryParse(section["AllowInterrupt"], out var allow) && allow;
        policy.MaxSamplerNodes = Positive(section["MaxSamplerNodes"], policy.MaxSamplerNodes);
        policy.MaxSaveNodes = Positive(section["MaxSaveNodes"], policy.MaxSaveNodes);
        policy.MaxLatentNodes = Positive(section["MaxLatentNodes"], policy.MaxLatentNodes);
        policy.MaxTotalSteps = Positive(section["MaxTotalSteps"], policy.MaxTotalSteps);
        policy.MaxTimeoutSeconds = Positive(section["MaxTimeoutSeconds"], policy.MaxTimeoutSeconds);
        policy.MaxConcurrency = Positive(section["MaxConcurrency"], policy.MaxConcurrency);
        policy.MaxQueueDepth = Positive(section["MaxQueueDepth"], policy.MaxQueueDepth);
        policy.MaxDownloadBytes = Positive(section["MaxDownloadBytes"], policy.MaxDownloadBytes);
        policy.MaxReferenceBytes = Math.Min(Positive(section["MaxReferenceBytes"], policy.MaxReferenceBytes), ComfyUiHostPolicy.DefaultMaxReferenceBytes);
        policy.MaxReferencePixels = Math.Min(Positive(section["MaxReferencePixels"], policy.MaxReferencePixels), ComfyUiHostPolicy.DefaultMaxReferencePixels);
    }

    private static IEnumerable<string> ReadList(string? scalar, IConfigurationSection children)
    {
        var values = children.GetChildren().Select(child => child.Value).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim());
        return string.IsNullOrWhiteSpace(scalar)
            ? values
            : scalar.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(values);
    }

    private static int Positive(string? value, int fallback)
        => int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static long Positive(string? value, long fallback)
        => long.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
