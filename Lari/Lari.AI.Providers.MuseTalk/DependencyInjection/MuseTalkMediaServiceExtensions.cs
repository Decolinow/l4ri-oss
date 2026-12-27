using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.MuseTalk.Configuration;
using Lari.AI.Providers.MuseTalk.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the local MuseTalk provider (<see cref="AddMuseTalk"/>).</summary>
public static class MuseTalkMediaServiceExtensions
{
    /// <summary>Name of the module, <c>musetalk-media</c>.</summary>
    public const string ModuleName = "musetalk-media";
    /// <summary>Name of the named <see cref="HttpClient"/> of the provider. It has an infinite client timeout (the client applies <c>TimeoutSeconds</c> itself) and the default redirect handling.</summary>
    public const string HttpClientName = "lari-musetalk-media";

    /// <summary>Registers the local MuseTalk adapter; model execution stays in the WSL2 FastAPI service.</summary>
    public static IServiceCollection AddMuseTalk(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "MuseTalk Local Talking Avatar")
        {
            IsMediaOnly = true,
            Parameters =
            [
                Parameter("TimeoutSeconds", "Request timeout", "Maximum time spent submitting, checking or fetching one local job", "3600") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("PollIntervalSeconds", "Poll interval", "Seconds between status checks", "3") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxDurationSeconds", "Maximum duration", "Local maximum output duration; the 4 GB GPU profile defaults to 30 seconds", "30") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("FramesPerSecond", "Image reference FPS", "FPS used when the reference is a still image (15 to 30)", "25") with { Type = ModuleParameterType.Int, Min = MuseTalkOptions.MinFramesPerSecond, Max = MuseTalkOptions.MaxFramesPerSecond, Unit = "fps" },
                ModuleParameterDefinition.HostOnly("BaseUrl", "Service URL", "Operator-owned WSL2 FastAPI endpoint of the MuseTalk service. A tenant cannot change it. Read from host configuration at start.", MuseTalkOptions.DefaultBaseUrl, ModuleParameterType.Url),
                ModuleParameterDefinition.HostOnly("ApiKey", "Service API key", "Optional bearer token shared with the MuseTalk service. Read from host configuration at start.", null, ModuleParameterType.Secret),
                ModuleParameterDefinition.HostOnly("MaxInputBytes", "Max input size", "Largest input (audio or reference media) sent to the service, in bytes. Read from host configuration at start.", "100000000", ModuleParameterType.Int, 1, null, "bytes"),
                ModuleParameterDefinition.HostOnly("MaxResultBytes", "Max result size", "Largest video fetched from the service, in bytes. Read from host configuration at start.", "500000000", ModuleParameterType.Int, 1, null, "bytes")
            ]
        });

        services.AddOptions<MuseTalkOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.BaseUrl = Read(configuration, "BaseUrl")
                ?? configuration["LARI_MUSETALK_BASE_URL"]
                ?? options.BaseUrl;
            options.ApiKey = Read(configuration, "ApiKey")
                ?? configuration["LARI_MUSETALK_API_KEY"]
                ?? options.ApiKey;
            options.TimeoutSeconds = ReadPositive(Read(configuration, "TimeoutSeconds"), options.TimeoutSeconds);
            options.PollIntervalSeconds = ReadPositive(Read(configuration, "PollIntervalSeconds"), options.PollIntervalSeconds);
            options.MaxDurationSeconds = ReadPositive(Read(configuration, "MaxDurationSeconds"), options.MaxDurationSeconds);
            options.FramesPerSecond = ReadPositive(Read(configuration, "FramesPerSecond"), options.FramesPerSecond);
            options.MaxInputBytes = ReadPositiveLong(Read(configuration, "MaxInputBytes"), options.MaxInputBytes);
            options.MaxResultBytes = ReadPositiveLong(Read(configuration, "MaxResultBytes"), options.MaxResultBytes);
        });

        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler());
        services.AddSingleton<ITalkingAvatarGenerationClientFactory, MuseTalkTalkingAvatarClientFactory>();
        return services;
    }

    /// <summary>
    /// A host setting: <c>Modules:musetalk-media:{name}</c> (the key the Configure dialog shows), else the older
    /// <c>Lari:Providers:MuseTalk:{name}</c> section.
    /// </summary>
    private static string? Read(IConfiguration configuration, string name)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[$"Lari:Providers:MuseTalk:{name}"];

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);

    private static int ReadPositive(string? value, int fallback)
        => int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static long ReadPositiveLong(string? value, long fallback)
        => long.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
}
