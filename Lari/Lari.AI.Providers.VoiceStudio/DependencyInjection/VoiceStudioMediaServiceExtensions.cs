using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.Configuration;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Speech;
using Lari.AI.Providers.VoiceStudio.VoiceCloning;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers VoiceStudio as a local speech synthesis and voice-cloning provider.</summary>
public static class VoiceStudioMediaServiceExtensions
{
    /// <summary>Name of the module, <c>voicestudio-media</c>.</summary>
    public const string ModuleName = "voicestudio-media";
    /// <summary>Name of the named <see cref="HttpClient"/> of the provider. It has an infinite client timeout (the client applies <c>TimeoutSeconds</c> itself) and never follows redirects, so the bearer key cannot be sent to another host.</summary>
    public const string HttpClientName = "lari-voicestudio-media";

    /// <summary>
    /// Registers the <c>voicestudio-media</c> module: its descriptor, the HTTP client, the operator host policy and the speech and
    /// voice-cloning factories. The host policy is read from <c>Lari:Providers:VoiceStudio</c> (<c>AllowedBaseHosts</c>, comma-separated
    /// or indexed, empty by default so no address is accepted until the operator lists one; <c>AllowInsecureLoopback</c>;
    /// <c>AllowInsecurePrivateNetwork</c>).
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddVoiceStudio(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "VoiceStudio Local Voice Library")
        {
            IsMediaOnly = true,
            Parameters =
            [
                Parameter("BaseUrl", "Service URL", "VoiceStudio service root. Its host must be listed by the operator in Lari:Providers:VoiceStudio:AllowedBaseHosts; it must use https, or http for a loopback host when the operator sets AllowInsecureLoopback, or for a listed private-network IP when the operator sets AllowInsecurePrivateNetwork", VoiceStudioOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("ApiKey", "API key", "Optional bearer key configured by VoiceStudio", IsRequired: false, IsSecret: true),
                Parameter("ModelId", "Speech engine", "Installed VoiceStudio engine id or tts-1 to use the active engine", VoiceStudioOptions.DefaultModelId) with { Type = ModuleParameterType.Enum, AllowedValues = [new("tts-1")], AllowCustomValue = true },
                Parameter("OutputFormat", "Audio format", "mp3, opus, aac, flac, wav or pcm", VoiceStudioOptions.DefaultOutputFormat) with { Type = ModuleParameterType.Enum, AllowedValues = [new("mp3"), new("opus"), new("aac"), new("flac"), new("wav"), new("pcm")] },
                Parameter("TimeoutSeconds", "Request timeout", "Maximum duration of one local speech or voice-cloning request; defaults to 20 minutes for cold model startup", VoiceStudioOptions.DefaultTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)) with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxTextCharacters", "Text limit", "Maximum number of characters per synthesis request", VoiceStudioOptions.DefaultMaxTextCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture)) with { Type = ModuleParameterType.Int, Min = 1, Unit = "characters" },
                Parameter("MaxRequestBytes", "Reference audio limit", "Maximum uploaded voice reference size", VoiceStudioOptions.DefaultMaxAudioBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)) with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                Parameter("MaxResponseBytes", "Audio response limit", "Maximum synthesized audio size", VoiceStudioOptions.DefaultMaxAudioBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)) with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }            ]
        });

        // A redirect is never followed, so the bearer key cannot be sent to another host.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddOptions<VoiceStudioHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(VoiceStudioHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.AllowInsecureLoopback = bool.TryParse(section["AllowInsecureLoopback"], out var loopback) && loopback;
            policy.AllowInsecurePrivateNetwork = bool.TryParse(section["AllowInsecurePrivateNetwork"], out var privateNetwork) && privateNetwork;
        });
        services.AddSingleton<ISpeechSynthesisClientFactory, VoiceStudioSpeechSynthesisClientFactory>();
        services.AddSingleton<IVoiceCloningClientFactory, VoiceStudioVoiceCloningClientFactory>();
        return services;
    }

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
