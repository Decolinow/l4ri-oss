using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the HeyGen talking-avatar provider (<see cref="AddHeyGen"/>).</summary>
public static class HeyGenMediaServiceExtensions
{
    /// <summary>Name of the module, <c>heygen-media</c>.</summary>
    public const string ModuleName = "heygen-media";
    /// <summary>Name of the named <see cref="HttpClient"/> of the provider. It has an infinite client timeout (the client applies <c>TimeoutSeconds</c> itself), follows redirects by hand so each target is checked against the download rules, and refuses private, loopback, link-local and metadata destinations unless the host allows them.</summary>
    public const string HttpClientName = "lari-heygen-media";

    /// <summary>
    /// Registers the <c>heygen-media</c> module: its descriptor, the options read from host configuration and the
    /// talking-avatar factory. The API key is read from <c>Modules:heygen-media:ApiKey</c>, then
    /// <c>Lari:Providers:HeyGen:ApiKey</c>, then <c>HEYGEN_API_KEY</c>. The download hosts are host policy
    /// (<c>Lari:Providers:HeyGen:DownloadHostAllowlist</c>, comma-separated or indexed; the tenant parameter can only
    /// narrow it) and <c>Lari:Providers:HeyGen:AllowPrivateDestinations</c> turns the connect-time destination guard off
    /// for a host behind a private egress proxy.
    /// </summary>
    public static IServiceCollection AddHeyGen(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "HeyGen Talking Avatar")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "HeyGen API key", IsRequired: true, IsSecret: true),
                Parameter("BaseUrl", "Base URL", "HeyGen API base URL", HeyGenOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("Mode", "Mode", "Type of the create-video request", "image") with { Type = ModuleParameterType.Enum, AllowedValues = [new("image")], AllowCustomValue = true, ValidationPattern = @"^[a-z_]+$", FormatHint = "a create-video type such as image" },
                Parameter("Resolution", "Resolution", "Output resolution: 720p or 1080p", "720p") with { Type = ModuleParameterType.Enum, AllowedValues = [new("720p"), new("1080p")] },
                Parameter("AspectRatio", "Aspect ratio", "Output aspect ratio: 16:9 or 9:16", "9:16") with { Type = ModuleParameterType.Enum, AllowedValues = [new("16:9"), new("9:16")] },
                Parameter("Fit", "Fit", "Framing of the image: cover or contain", "cover") with { Type = ModuleParameterType.Enum, AllowedValues = [new("cover"), new("contain")] },
                Parameter("Engine", "Engine", "Engine name; not sent when empty", null),
                Parameter("Expressiveness", "Expressiveness", "Expressiveness; not sent when empty", null),
                Parameter("DefaultVoiceId", "Default voice", "Voice used for a script when a request names none", null),
                Parameter("PollIntervalSeconds", "Poll interval", "Seconds between status checks", "5") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxPollAttempts", "Poll attempts", "Maximum status checks per render", "240") with { Type = ModuleParameterType.Int, Min = 1 },
                Parameter("TimeoutSeconds", "Timeout", "Timeout of one HTTP call, in seconds", "1800") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxRetryAfterSeconds", "Max Retry-After", "Longest Retry-After waited out before a retry; a longer one fails the call, in seconds", "60") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxDurationSeconds", "Max duration", "Longest video requested, in seconds", "180") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("PreferAssetUpload", "Upload assets", "Upload image and audio bytes as assets", "true") with { Type = ModuleParameterType.Bool },
                Parameter("EnablePersistentAvatars", "Stored avatars", "Allow a request to name a stored avatar", "false") with { Type = ModuleParameterType.Bool },
                Parameter("DownloadHostAllowlist", "Download hosts", "Comma-separated hosts a result may be downloaded from; can only narrow the host operator list", "heygen.ai") with { Type = ModuleParameterType.List },
                Parameter("MaxDownloadBytes", "Max download bytes", "Largest video downloaded, in bytes", "500000000") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }
            ]
        });
        services.AddOptions<HeyGenOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Modules:heygen-media:ApiKey"]
                ?? configuration["Lari:Providers:HeyGen:ApiKey"]
                ?? configuration["HEYGEN_API_KEY"]
                ?? options.ApiKey;
            options.BaseUrl = configuration["Modules:heygen-media:BaseUrl"] ?? options.BaseUrl;
            var section = configuration.GetSection("Lari:Providers:HeyGen:DownloadHostAllowlist");
            var hosts = SafeMediaHostPolicy.Parse(configuration["Lari:Providers:HeyGen:DownloadHostAllowlist"], section.GetChildren().Select(child => child.Value));
            if (hosts.Count > 0)
            {
                options.DownloadHostAllowlist = hosts;
            }
        });
        // The client applies its own per-call timeout (TimeoutSeconds, tenant-configurable). Redirects are followed
        // by hand so each target is checked against the download rules, and every connection refuses a private,
        // loopback, link-local or metadata destination.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => SafeMediaHttpHandler.Create(
                bool.TryParse(provider.GetService<IConfiguration>()?["Lari:Providers:HeyGen:AllowPrivateDestinations"], out var allow) && allow));
        services.AddSingleton<ITalkingAvatarGenerationClientFactory, HeyGenTalkingAvatarClientFactory>();
        return services;
    }

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
