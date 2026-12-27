using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Embeddings;
using Lari.AI.Providers.Pollinations.Media;
using Lari.AI.Providers.Pollinations.Models;
using Lari.AI.Providers.Pollinations.Pricing;
using Lari.AI.Providers.Pollinations.Transport;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the Pollinations provider.</summary>
public static class PollinationsServiceExtensions
{
    /// <summary>
    /// Registers the Pollinations chat, embedding, model, pricing and media
    /// adapters. Per-tenant hosts can use the factories while simple hosts can
    /// resolve the default typed clients directly.
    /// </summary>
    public static IServiceCollection AddPollinations(
        this IServiceCollection services,
        Action<PollinationsOptions> configure)
    {
        services.AddPollinations();
        services.PostConfigure(configure);
        return services;
    }

    /// <summary>
    /// Registers Pollinations using host configuration and the same
    /// <c>Modules:pollinations:*</c> convention as the other LARI providers.
    /// The legacy <c>POLLINATIONS_API_KEY</c> environment variable is also
    /// accepted.
    /// </summary>
    public static IServiceCollection AddPollinations(this IServiceCollection services)
    {
        services.AddPollinationsModule();

        services.AddOptions<PollinationsOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                options.ApiKey = ReadHostConfig(configuration, "ApiKey", "POLLINATIONS_API_KEY") ?? options.ApiKey;
                options.BaseUrl = ReadHostConfig(configuration, "BaseUrl", null) ?? options.BaseUrl;
                options.Model = ReadHostConfig(configuration, "Model", "POLLINATIONS_MODEL") ?? options.Model;
                options.EmbedModel = ReadHostConfig(configuration, "EmbedModel", "POLLINATIONS_EMBED_MODEL") ?? options.EmbedModel;
                options.ImageModel = ReadHostConfig(configuration, "ImageModel", "POLLINATIONS_IMAGE_MODEL") ?? options.ImageModel;
                options.VideoModel = ReadHostConfig(configuration, "VideoModel", "POLLINATIONS_VIDEO_MODEL") ?? options.VideoModel;
                options.SpeechModel = ReadHostConfig(configuration, "SpeechModel", "POLLINATIONS_SPEECH_MODEL") ?? options.SpeechModel;
                options.TextTimeoutSeconds = Positive(configuration, "TextTimeoutSeconds", options.TextTimeoutSeconds);
                options.ImageTimeoutSeconds = Positive(configuration, "ImageTimeoutSeconds", options.ImageTimeoutSeconds);
                options.VideoTimeoutSeconds = Positive(configuration, "VideoTimeoutSeconds", options.VideoTimeoutSeconds);
                options.AudioTimeoutSeconds = Positive(configuration, "AudioTimeoutSeconds", options.AudioTimeoutSeconds);
                options.MaxRetries = Positive(configuration, "MaxRetries", options.MaxRetries);
                options.RetryBaseDelaySeconds = Positive(configuration, "RetryBaseDelaySeconds", options.RetryBaseDelaySeconds);
            });

        services.AddOptions<PollinationsHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(PollinationsHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.DownloadHostAllowlist = ProviderEndpointPolicy.ReadOperatorHosts(
                section["DownloadHostAllowlist"],
                section.GetSection("DownloadHostAllowlist").GetChildren().Select(child => child.Value),
                policy.DownloadHostAllowlist);
        });

        // A redirect is never followed, so the optional bearer key cannot be sent to another host.
        services.AddHttpClient("lari-pollinations", (provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<PollinationsOptions>>().Value;
            client.Timeout = TimeSpan.FromSeconds(Math.Max(
                options.TextTimeoutSeconds,
                Math.Max(options.ImageTimeoutSeconds, Math.Max(options.VideoTimeoutSeconds, options.AudioTimeoutSeconds))));
            PollinationsTransport.ConfigureHttpClient(client, options);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddTransient<PollinationsChatClient>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<PollinationsOptions>>().Value;
            return new PollinationsChatClient(
                options,
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("lari-pollinations"));
        });

        services.AddSingleton<PollinationsModelCatalog>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<PollinationsOptions>>().Value;
            return new PollinationsModelCatalog(
                options,
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("lari-pollinations"));
        });
        services.AddSingleton<ILariModelProvider>(provider => provider.GetRequiredService<PollinationsModelCatalog>());
        services.AddSingleton<IPricingProvider, PollinationsPricingProvider>();

        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("pollinations", (provider, _) =>
        {
            var options = provider.GetRequiredService<IOptions<PollinationsOptions>>().Value;
            return new PollinationsEmbeddingGenerator(
                options,
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("lari-pollinations"));
        });

        services.AddSingleton<IChatClientFactory, PollinationsChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, PollinationsEmbeddingGeneratorFactory>();
        services.AddSingleton<IImageGenerationClientFactory, PollinationsImageGenerationClientFactory>();
        services.AddSingleton<IVideoGenerationClientFactory, PollinationsVideoGenerationClientFactory>();
        services.AddSingleton<ISpeechSynthesisClientFactory, PollinationsSpeechSynthesisClientFactory>();
        return services;
    }

    private static IServiceCollection AddPollinationsModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "pollinations",
            ModuleCategory.ModelProvider,
            "Pollinations")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "Optional Pollinations secret key", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("BaseUrl", "Base URL", "Pollinations API base URL, https only, on a host of the operator list (Lari:Providers:Pollinations:AllowedBaseHosts)", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("Model", "Default chat model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultChatModel) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("EmbedModel", "Embedding model", "Default Pollinations embedding model", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultEmbedModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("openai-3-small")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "embedding" },
                new ModuleParameterDefinition("ImageModel", "Image model", "Default Pollinations image model", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultImageModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("zimage")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "image" },
                new ModuleParameterDefinition("VideoModel", "Video model", "Default Pollinations video model", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultVideoModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("veo")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "video" },
                new ModuleParameterDefinition("SpeechModel", "Speech model", "Default Pollinations speech model", IsRequired: false, IsSecret: false, DefaultValue: PollinationsOptions.DefaultSpeechModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("openai/tts-1"), new("elevenlabs")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "speech" },
                new ModuleParameterDefinition("TextTimeoutSeconds", "Text timeout", "Chat request timeout", IsRequired: false, IsSecret: false, DefaultValue: "300") { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("ImageTimeoutSeconds", "Image timeout", "Image request timeout", IsRequired: false, IsSecret: false, DefaultValue: "600") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("VideoTimeoutSeconds", "Video timeout", "Video request timeout", IsRequired: false, IsSecret: false, DefaultValue: "1200") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("AudioTimeoutSeconds", "Audio timeout", "Audio request timeout", IsRequired: false, IsSecret: false, DefaultValue: "300") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("MaxRetries", "Maximum retries", "Retry count for 429/502/503/504", IsRequired: false, IsSecret: false, DefaultValue: "3") { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 0 },
                new ModuleParameterDefinition("RetryBaseDelaySeconds", "Retry delay", "Exponential retry base delay", IsRequired: false, IsSecret: false, DefaultValue: "2") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" }
            ]
        });

        return services;
    }

    private static string? ReadHostConfig(IConfiguration configuration, string parameterName, string? legacyKey)
    {
        var value = configuration[$"Modules:pollinations:{parameterName}"];
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        value = configuration[$"Lari:Providers:Pollinations:{parameterName}"];
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return legacyKey is null ? null : configuration[legacyKey];
    }

    private static int Positive(IConfiguration configuration, string parameterName, int fallback)
        => int.TryParse(ReadHostConfig(configuration, parameterName, null), out var value) && value > 0
            ? value
            : fallback;
}
