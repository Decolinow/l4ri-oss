using System.Globalization;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Providers.LocalSpeech;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Http;
using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the voice-realtime service as the local speech and transcription provider.</summary>
public static class LocalSpeechServiceExtensions
{
    /// <summary>Name of the module, <c>local-speech</c>.</summary>
    public const string ModuleName = VoiceEngineOptions.LocalModuleName;
    /// <summary>Name of the named <see cref="HttpClient"/>. It connects only to internal addresses and follows no redirect.</summary>
    public const string HttpClientName = "lari-local-speech";

    /// <summary>
    /// Registers the <c>local-speech</c> module and its speech, transcription and streaming transcription factories. The
    /// operator policy is read from <c>Lari:Providers:LocalSpeech</c> (<c>AllowedBaseHosts</c> and <c>TokenFile</c>).
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddLocalSpeech(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "Local Speech")
        {
            IsMediaOnly = true,
            Parameters =
            [
                Parameter("BaseUrl", "Service URL", "Voice service root. It must be an internal address whose host the operator accepts in Lari:Providers:LocalSpeech:AllowedBaseHosts", LocalSpeechOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("DefaultVoice", "Default voice", "Voice used for Portuguese speech when none is chosen", LocalSpeechOptions.DefaultVoiceId),
                Number("TimeoutSeconds", "Request timeout", "Maximum duration of one request", LocalSpeechOptions.DefaultTimeoutSeconds, "seconds"),
                Number("MaxTextCharacters", "Text limit", "Maximum number of characters per speech request", LocalSpeechOptions.DefaultMaxTextCharacters, "characters"),
                Number("MaxAudioBytes", "Audio limit", "Maximum size of audio sent for transcription", LocalSpeechOptions.DefaultMaxAudioBytes, "bytes"),
                Number("MaxResponseBytes", "Response limit", "Maximum size of a response", LocalSpeechOptions.DefaultMaxResponseBytes, "bytes")
            ]
        });

        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new TransientHttpRetryHandler())
            .ConfigurePrimaryHttpMessageHandler(() => LocalSpeechHttpHandler.Create());
        services.AddOptions<LocalSpeechHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(LocalSpeechHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.TokenFile = section["TokenFile"] ?? policy.TokenFile;
        });
        services.AddSingleton<LocalSpeechClientFactory>();
        services.AddSingleton<ISpeechSynthesisClientFactory>(provider => provider.GetRequiredService<LocalSpeechClientFactory>());
        services.AddSingleton<ITranscriptionClientFactory>(provider => provider.GetRequiredService<LocalSpeechClientFactory>());
        services.AddSingleton<IStreamingTranscriptionClientFactory>(provider => provider.GetRequiredService<LocalSpeechClientFactory>());
        return services;
    }

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);

    private static ModuleParameterDefinition Number(string name, string label, string description, long defaultValue, string unit)
        => Parameter(name, label, description, defaultValue.ToString(CultureInfo.InvariantCulture))
            with { Type = ModuleParameterType.Int, Min = 1, Unit = unit };
}
