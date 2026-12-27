using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the fal image-to-video provider (<see cref="AddFal"/>).</summary>
public static class FalMediaServiceExtensions
{
    /// <summary>Name of the module, <c>fal-media</c>.</summary>
    public const string ModuleName = "fal-media";
    /// <summary>Name of the named <see cref="HttpClient"/> of the provider. It has an infinite client timeout (the client applies <c>TimeoutSeconds</c> itself), follows redirects by hand so each target is checked against the download rules, and refuses private, loopback, link-local and metadata destinations unless the host allows them.</summary>
    public const string HttpClientName = "lari-fal-media";

    /// <summary>
    /// Registers the <c>fal-media</c> module: its descriptor, the options read from host configuration and the
    /// image-to-video factory. The API key is read from <c>Modules:fal-media:ApiKey</c>, then
    /// <c>Lari:Providers:Fal:ApiKey</c>, then <c>FAL_KEY</c>. The hosts a tenant <c>BaseUrl</c> may use are host policy
    /// (<c>Lari:Providers:Fal:AllowedBaseHosts</c>, default <c>fal.run</c>, https only). The download hosts are host policy
    /// (<c>Lari:Providers:Fal:DownloadHostAllowlist</c>, comma-separated or indexed; the tenant parameter can only narrow
    /// it) and <c>Lari:Providers:Fal:AllowPrivateDestinations</c> turns the connect-time destination guard off for a host
    /// behind a private egress proxy.
    /// </summary>
    public static IServiceCollection AddFal(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "fal Image to Video")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "fal API key", IsRequired: true, IsSecret: true),
                Parameter("BaseUrl", "Base URL", "fal queue base URL", FalOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("ModelId", "Model", "fal model path", FalOptions.DefaultModelId) with { Type = ModuleParameterType.Enum, AllowedValues = [new("fal-ai/kling-video/v2.6/pro/image-to-video")], AllowCustomValue = true, ValidationPattern = @"^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)+$", FormatHint = "a fal model path such as fal-ai/name/version" },
                Parameter("NegativePrompt", "Negative prompt", "Terms the video should avoid", FalOptions.DefaultNegativePrompt),
                Parameter("GenerateAudio", "Generate audio", "Native audio of the video", "false") with { Type = ModuleParameterType.Bool },
                Parameter("EnableSafetyChecker", "Safety checker", "Provider safety checker", "true") with { Type = ModuleParameterType.Bool },
                Parameter("PollIntervalSeconds", "Poll interval", "Seconds between status checks", "3") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxPollAttempts", "Poll attempts", "Maximum status checks per render", "200") with { Type = ModuleParameterType.Int, Min = 1 },
                Parameter("StartTimeoutSeconds", "Start timeout", "Seconds a request may wait in the queue before it starts", "600") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("TimeoutSeconds", "Timeout", "Timeout of one HTTP call, in seconds", "900") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxRetryAfterSeconds", "Max Retry-After", "Longest Retry-After waited out before a retry; a longer one fails the call, in seconds", "60") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxDurationSeconds", "Max duration", "Longest video, in seconds", "10") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("DownloadHostAllowlist", "Download hosts", "Comma-separated hosts a result may be downloaded from; can only narrow the host operator list", "fal.media") with { Type = ModuleParameterType.List },
                Parameter("MaxDownloadBytes", "Max download bytes", "Largest result downloaded, in bytes", "200000000") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }
            ]
        });
        services.AddOptions<FalOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Modules:fal-media:ApiKey"]
                ?? configuration["Lari:Providers:Fal:ApiKey"]
                ?? configuration["FAL_KEY"]
                ?? options.ApiKey;
            options.BaseUrl = configuration["Modules:fal-media:BaseUrl"] ?? options.BaseUrl;
            options.ModelId = configuration["Modules:fal-media:ModelId"] ?? options.ModelId;
            options.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                configuration["Lari:Providers:Fal:AllowedBaseHosts"],
                configuration.GetSection("Lari:Providers:Fal:AllowedBaseHosts").GetChildren().Select(child => child.Value),
                options.AllowedBaseHosts);
            var section = configuration.GetSection("Lari:Providers:Fal:DownloadHostAllowlist");
            var hosts = SafeMediaHostPolicy.Parse(configuration["Lari:Providers:Fal:DownloadHostAllowlist"], section.GetChildren().Select(child => child.Value));
            if (hosts.Count > 0)
            {
                options.DownloadHostAllowlist = hosts;
            }
        });
        // The client applies its own per-call timeout (TimeoutSeconds, tenant-configurable).
        // Redirects are followed by hand so each target is checked against the download rules, and every connection
        // refuses a private, loopback, link-local or metadata destination.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => SafeMediaHttpHandler.Create(
                bool.TryParse(provider.GetService<IConfiguration>()?["Lari:Providers:Fal:AllowPrivateDestinations"], out var allow) && allow));
        services.AddSingleton<IVideoGenerationClientFactory, FalImageToVideoGenerationClientFactory>();
        return services;
    }

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
