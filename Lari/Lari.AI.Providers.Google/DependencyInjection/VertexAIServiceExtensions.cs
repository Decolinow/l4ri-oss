using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Lari.AI.Providers.Google.Media;
using Lari.AI.Providers.Google.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the Google Vertex AI chat, embedding, pricing and Imagen/Veo media modules.</summary>
public static class VertexAIServiceExtensions
{
    /// <summary>
    /// Registers the <c>google-media</c> module (Imagen and Veo): its descriptor, options read from <c>Modules:google-media:*</c>, the host policy
    /// (<c>Lari:Providers:GoogleMedia</c>), an HTTP client that never follows redirects (so the access token cannot reach another host) and the image and video factories.
    /// </summary>
    /// <param name="services">Service collection to extend.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddGoogleMediaGeneration(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "google-media", ModuleCategory.ModelProvider, "Google Imagen and Veo")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ProjectId", "Project ID", "GCP project ID", IsRequired: true, IsSecret: false),
                new ModuleParameterDefinition("ServiceAccountKey", "Service account key", "The JSON key file of a Google Cloud service account allowed to use Vertex AI (Imagen and Veo). Stored encrypted and never shown again. Empty: the credentials of this installation, only when the operator allows it", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("Location", "Location", "Vertex AI region", IsRequired: false, IsSecret: false, DefaultValue: "us-central1") { Type = ModuleParameterType.Enum, AllowedValues = [new("us-central1")], AllowCustomValue = true, ValidationPattern = @"^[a-z]+-[a-z]+\d+$", FormatHint = "a region code such as us-central1" },
                new ModuleParameterDefinition("ImagenModel", "Imagen model", "Imagen model id for text-to-image. No default: image generation fails with google_media_model_not_configured until it is set to a model available in your project", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("ImagenEditModel", "Imagen edit model", "Imagen model id for edits and for generation with reference images. No default: those calls fail with google_media_model_not_configured until it is set", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("VideoModel", "Veo model", "Veo model id for video generation. No default: video generation fails with google_media_model_not_configured until it is set to a model available in your project", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("VideoResolution", "Veo resolution", "Resolution of the generated video: 720p, 1080p or 4k. Higher resolutions cost more and need a model that supports them", IsRequired: false, IsSecret: false, DefaultValue: GoogleMediaOptions.DefaultVideoResolution) { Type = ModuleParameterType.Enum, AllowedValues = [new("720p"), new("1080p"), new("4k")] },
                new ModuleParameterDefinition("BaseUrl", "API base URL", "Vertex AI REST base URL, https only, on a host of the operator list (Lari:Providers:GoogleMedia:AllowedBaseHosts)", IsRequired: false, IsSecret: false, DefaultValue: "https://aiplatform.googleapis.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("TimeoutSeconds", "Timeout", "Provider timeout", IsRequired: false, IsSecret: false, DefaultValue: "900") { Type = ModuleParameterType.Int, Min = 1, Max = GoogleMediaOptions.MaxTimeoutSeconds, Unit = "seconds" },
                new ModuleParameterDefinition("PollIntervalSeconds", "Poll interval", "Veo operation poll interval", IsRequired: false, IsSecret: false, DefaultValue: "5") { Type = ModuleParameterType.Int, Min = 1, Max = GoogleMediaOptions.MaxPollIntervalSeconds, Unit = "seconds" },
                new ModuleParameterDefinition("MaxPollAttempts", "Poll attempts", "Maximum Veo polling attempts", IsRequired: false, IsSecret: false, DefaultValue: "180") { Type = ModuleParameterType.Int, Min = 1, Max = GoogleMediaOptions.MaxPollAttemptsLimit },
                new ModuleParameterDefinition("MaxDownloadBytes", "Max download bytes", "Largest Veo output downloaded from Cloud Storage, in bytes", IsRequired: false, IsSecret: false, DefaultValue: GoogleMediaOptions.DefaultMaxDownloadBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)) { Type = ModuleParameterType.Int, Min = 1, Max = GoogleMediaOptions.MaxDownloadBytesLimit, Unit = "bytes" }
            ]
        });

        services.AddOptions<GoogleMediaOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ProjectId = configuration["Modules:google-media:ProjectId"]
                ?? configuration["GOOGLE_PROJECT_ID"]
                ?? options.ProjectId;
            options.Location = configuration["Modules:google-media:Location"] ?? options.Location;
            options.ImagenModel = configuration["Modules:google-media:ImagenModel"] ?? options.ImagenModel;
            options.ImagenEditModel = configuration["Modules:google-media:ImagenEditModel"] ?? options.ImagenEditModel;
            options.VideoModel = configuration["Modules:google-media:VideoModel"] ?? options.VideoModel;
            options.BaseUrl = configuration["Modules:google-media:BaseUrl"] ?? options.BaseUrl;
            options.VideoResolution = GoogleImagenGenerationClientFactory.NormalizeResolution(configuration["Modules:google-media:VideoResolution"]) ?? options.VideoResolution;
            if (int.TryParse(configuration["Modules:google-media:TimeoutSeconds"], out var timeout) && timeout > 0)
                options.TimeoutSeconds = timeout;
            if (int.TryParse(configuration["Modules:google-media:PollIntervalSeconds"], out var interval) && interval > 0)
                options.PollIntervalSeconds = interval;
            if (int.TryParse(configuration["Modules:google-media:MaxPollAttempts"], out var attempts) && attempts > 0)
                options.MaxPollAttempts = attempts;
            if (long.TryParse(configuration["Modules:google-media:MaxDownloadBytes"], out var maxDownload) && maxDownload > 0)
                options.MaxDownloadBytes = maxDownload;
        });
        services.AddOptions<GoogleMediaHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(GoogleMediaHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.AllowHostCredentials = bool.TryParse(section["AllowHostCredentials"], out var allowed) && allowed;
        });
        // A redirect is never followed, so the ADC bearer token cannot be sent to another host.
        services.AddHttpClient(GoogleMediaHostPolicy.HttpClientName, (provider, client) =>
        {
            client.Timeout = TimeSpan.FromSeconds(provider.GetRequiredService<IOptions<GoogleMediaOptions>>().Value.TimeoutSeconds);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler());
        services.AddSingleton<IImageGenerationClientFactory, GoogleImagenGenerationClientFactory>();
        services.AddSingleton<IVideoGenerationClientFactory, GoogleVeoGenerationClientFactory>();
        return services;
    }

    /// <summary>
    /// Registers Google Vertex AI with an eagerly-supplied configuration —
    /// see the matching remarks on
    /// <c>OpenRouterServiceExtensions.AddOpenRouter</c> for why the
    /// parameterless <see cref="AddVertexAIChatClient(IServiceCollection)"/>
    /// overload is preferred for a tenant-aware host.
    /// </summary>
    public static IServiceCollection AddVertexAIChatClient(
        this IServiceCollection services,
        Action<VertexAIOptions> configure)
    {
        services.AddVertexAIChatClient();
        services.PostConfigure(configure);
        return services;
    }

    /// <summary>
    /// Registers Google Vertex AI with host-config–resolved options and a
    /// default <see cref="VertexAIChatClient"/> and embedding generator.
    /// All values are populated from <c>IConfiguration</c> (environment/
    /// appsettings via the <c>Modules__google__*</c> convention or legacy
    /// env vars).
    /// </summary>
    public static IServiceCollection AddVertexAIChatClient(this IServiceCollection services)
    {
        services.AddVertexAIModule();

        services.AddOptions<GoogleVertexHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(GoogleVertexHostPolicy.ConfigurationSection);
            policy.AllowedApiEndpoints = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedApiEndpoints"],
                section.GetSection("AllowedApiEndpoints").GetChildren().Select(child => child.Value),
                policy.AllowedApiEndpoints);
            policy.AllowHostCredentials = bool.TryParse(section["AllowHostCredentials"], out var allowed) && allowed;
        });

        services.AddOptions<VertexAIOptions>()
            .Configure<IConfiguration, IOptions<GoogleVertexHostPolicy>>((options, configuration, hostPolicy) =>
            {
                var projectId = ReadHostConfig(configuration, "google", "ProjectId", "GOOGLE_PROJECT_ID");
                if (projectId is not null)
                    options.ProjectId = projectId;

                var location = ReadHostConfig(configuration, "google", "Location", "GOOGLE_LOCATION");
                if (location is not null)
                    options.Location = location;

                var modelId = ReadHostConfig(configuration, "google", "ModelId", "GOOGLE_MODEL_ID");
                if (modelId is not null)
                    options.ModelId = modelId;

                var embedModel = ReadHostConfig(configuration, "google", "EmbedModel", null);
                if (embedModel is not null)
                    options.EmbedModel = embedModel;

                var apiEndpoint = ReadHostConfig(configuration, "google", "ApiEndpoint", null);
                if (apiEndpoint is not null)
                {
                    // A host misconfiguration fails when the options are first resolved, naming the host.
                    ProviderEndpointPolicy.ValidateEndpointHost(apiEndpoint, hostPolicy.Value.AllowedApiEndpoints, "Vertex AI");
                    options.ApiEndpoint = apiEndpoint;
                }

                var modelPublisher = ReadHostConfig(configuration, "google", "ModelPublisher", null);
                if (modelPublisher is not null)
                    options.ModelPublisher = modelPublisher;

                var modelPath = ReadHostConfig(configuration, "google", "ModelPath", null);
                if (modelPath is not null)
                    options.ModelPath = modelPath;

                var cachedContent = ReadHostConfig(configuration, "google", "CachedContent", null);
                if (cachedContent is not null)
                    options.CachedContent = cachedContent;

                var safetySettings = ReadHostConfig(configuration, "google", "SafetySettings", null);
                if (safetySettings is not null)
                    options.SafetySettings = SafetySettingDescriptor.ParseList(safetySettings);

                var thinkingLevel = ReadHostConfig(configuration, "google", "DefaultThinkingLevel", null);
                if (!string.IsNullOrWhiteSpace(thinkingLevel))
                    options.DefaultThinkingLevel = thinkingLevel.Trim();
            });

        services.AddSingleton<IValidateOptions<VertexAIOptions>, VertexAIOptionsValidator>();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<VertexAIOptions>>().Value);
        services.AddSingleton<VertexAIChatClient>();
        services.AddKeyedSingleton<IChatClient>("google", (sp, key) => sp.GetRequiredService<VertexAIChatClient>());
        services.AddTransient<ILariModelProvider>(sp => sp.GetRequiredService<VertexAIChatClient>());
        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("google", (sp, key) =>
            new VertexAIEmbeddingGenerator(
                sp.GetRequiredService<IOptions<VertexAIOptions>>().Value));

        services.AddHttpClient("lari-vertex-ai-pricing");
        services.AddSingleton<IPricingProvider, VertexAIPricingProvider>(sp =>
            new VertexAIPricingProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("lari-vertex-ai-pricing"),
                sp.GetRequiredService<IOptions<VertexAIOptions>>().Value.Location));

        return services;
    }

    private static IServiceCollection AddVertexAIModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "google", ModuleCategory.ModelProvider, "Google Vertex AI")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ProjectId", "Project ID", "GCP project ID", IsRequired: true, IsSecret: false),
                new ModuleParameterDefinition("Location", "Location", "GCP location (e.g. us-central1)", IsRequired: false, IsSecret: false, DefaultValue: "us-central1") { Type = ModuleParameterType.Enum, AllowedValues = [new("us-central1")], AllowCustomValue = true, ValidationPattern = @"^[a-z]+-[a-z]+\d+$", FormatHint = "a region code such as us-central1" },
                new ModuleParameterDefinition("ModelId", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: false, IsSecret: false, DefaultValue: VertexAIOptions.DefaultModelId) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("EmbedModel", "Embedding Model", "Vertex AI embedding model identifier", IsRequired: false, IsSecret: false, DefaultValue: VertexAIOptions.DefaultEmbedModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("text-embedding-005")], AllowCustomValue = true },
                new ModuleParameterDefinition("ApiEndpoint", "API Endpoint", "Custom API endpoint override (host or host:port); must be on the host operator list (Lari:Providers:GoogleVertex:AllowedApiEndpoints)", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String, ValidationPattern = @"^[A-Za-z0-9.-]+(:\d{1,5})?$", FormatHint = "host or host:port" },
                new ModuleParameterDefinition("ModelPublisher", "Model Publisher", "Publisher segment of the model path", IsRequired: false, IsSecret: false, DefaultValue: "google") { Type = ModuleParameterType.Enum, AllowedValues = [new("google")], AllowCustomValue = true, ValidationPattern = @"^[a-z0-9][a-z0-9-]*$", FormatHint = "a lower-case publisher id" },
                new ModuleParameterDefinition("ModelPath", "Model Path", "Full model resource path override", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String, ValidationPattern = @"^projects/[^/]+/locations/[^/]+/publishers/[^/]+/models/[^/]+$", FormatHint = "projects/{project}/locations/{location}/publishers/{publisher}/models/{model}" },
                new ModuleParameterDefinition("DefaultThinkingLevel", "Default thinking level", "How much the model thinks when the agent sets no reasoning: minimal, low, medium or high (a Gemini 2.5 model gets the matching token budget). Empty keeps the model default. Thinking is billed as output.", IsRequired: false, IsSecret: false) { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("minimal"), new("low"), new("medium"), new("high")] },
                new ModuleParameterDefinition("CachedContent", "Cached Content", "Cached content resource name", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("SafetySettings", "Safety Settings", "Semicolon-separated Category=Threshold pairs", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String, ValidationPattern = @"^\s*\w+\s*=\s*\w+(\s*;\s*\w+\s*=\s*\w+)*\s*;?\s*$", FormatHint = "Category=Threshold;Category=Threshold" }
            ]
        });

        services.AddSingleton<IChatClientFactory, VertexAIChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, VertexAIEmbeddingGeneratorFactory>();
        return services;
    }

    private static string? ReadHostConfig(IConfiguration configuration, string moduleName, string parameterName, string? legacyKey)
    {
        var value = configuration[$"Modules:{moduleName}:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
            return value;
        return legacyKey is not null ? configuration[legacyKey] : null;
    }
}
