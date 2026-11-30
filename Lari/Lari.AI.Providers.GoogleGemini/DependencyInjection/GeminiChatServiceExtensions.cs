using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the <c>google-gemini</c> chat and embedding module.</summary>
public static class GeminiChatServiceExtensions
{
    /// <summary>Module id: <c>google-gemini</c>.</summary>
    public const string ModuleName = GeminiOptions.ChatModuleName;
    /// <summary>Name of the named HTTP client used by this module: <c>lari-google-gemini</c>.</summary>
    public const string HttpClientName = "lari-google-gemini";

    /// <summary>
    /// Registers the <c>google-gemini</c> module: Gemini API chat (<c>generateContent</c>, streaming, tools, structured
    /// output, thinking) and embeddings, authenticated by an API key from Google AI Studio. Select it with
    /// <c>DefaultAgent:ChatClientName=google-gemini</c> or per agent. The key is a tenant secret, sent only as the
    /// <c>x-goog-api-key</c> header to the host of <c>BaseUrl</c>, which must be on the host policy list
    /// (<c>Lari:Providers:GoogleGemini:AllowedBaseHosts</c>, the policy of the media module). It is a separate module from
    /// <c>google-gemini-media</c> (<see cref="GeminiMediaServiceExtensions.AddGoogleGeminiMedia"/>); the tenant enters
    /// the key in each module it enables. Can be called together with the media module, in any order.
    /// </summary>
    public static IServiceCollection AddGoogleGeminiChat(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "Google Gemini API (chat and embeddings)")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "Gemini API key from Google AI Studio. Use a project with billing enabled: the free tier uses prompts and answers to improve Google products.", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("ModelId", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: false, IsSecret: false, DefaultValue: GeminiOptions.DefaultChatModel) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true, ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", FormatHint = "a model id" },
                new ModuleParameterDefinition("EmbedModel", "Embedding model", "Embedding model id. gemini-embedding-001 is text only and takes a task type; gemini-embedding-2 is multimodal and its vectors are not compatible with gemini-embedding-001.", IsRequired: false, IsSecret: false, DefaultValue: GeminiOptions.DefaultEmbeddingModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("gemini-embedding-001"), new("gemini-embedding-2")], AllowCustomValue = true, ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", FormatHint = "a model id" },
                Parameter("EmbedDimensions", "Embedding dimensions", "Output size of embeddings, 128 to 3072; empty keeps the model default (3072). Smaller sizes save storage; they must match the vector store.", null) with { Type = ModuleParameterType.Int, Min = 128, Max = 3072 },
                Parameter("BaseUrl", "Base URL", "Gemini API base URL, https only, on a host the operator allows", GeminiOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("ChatTimeoutSeconds", "Timeout", "Deadline of one chat or embedding call, retries and the whole stream included, in seconds", "300") with { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("StreamIdleTimeoutSeconds", "Stream idle timeout (s)", "Seconds without a received line after which a stream is abandoned. 0 disables.", "120") with { Type = ModuleParameterType.Int, Min = 0, Max = 3600, Unit = "seconds" },
                Parameter("DefaultThinkingLevel", "Default thinking level", "How much the model thinks when the agent sets no reasoning: minimal, low, medium or high (a model that takes a token budget gets the matching budget). Empty keeps the model default. Thinking is billed as output.", null) with { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("minimal"), new("low"), new("medium"), new("high")] },
                Parameter("MaxRetries", "Max retries", "Retries after a rate limit (429) or a server error (5xx), honoring Retry-After; lowered to the host ceiling. A stream is retried only before its first byte.", "2") with { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 0 },
                Parameter("RetryBaseDelaySeconds", "Retry delay", "Base of the exponential delay when the service sends no Retry-After, in seconds", "2") with { Type = ModuleParameterType.Int, Min = 0, Unit = "seconds" },
                Parameter("ModelCatalogCacheMinutes", "Model list cache (minutes)", "Minutes the model list is cached per credential; 0 disables the cache.", "10") with { Type = ModuleParameterType.Int, Min = 0, Unit = "minutes" }
            ]
        });
        GeminiMediaServiceExtensions.RegisterHostPolicy(services);

        // The client applies its own deadlines. A redirect is never followed, so the key cannot travel to another host, and
        // every connection refuses a private, loopback, link-local or metadata destination unless the operator turned the
        // guard off for a private egress proxy.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => SafeMediaHttpHandler.Create(
                provider.GetService<IOptions<GeminiHostPolicy>>()?.Value.AllowPrivateDestinations == true));
        services.TryAddSingleton(_ => new GeminiModelCatalogCache());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChatClientFactory, GeminiChatClientFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEmbeddingGeneratorFactory, GeminiEmbeddingGeneratorFactory>());
        return services;
    }

    /// <summary>Registers every Gemini API module: <c>google-gemini</c> (chat, embeddings) and <c>google-gemini-media</c> (image, video).</summary>
    public static IServiceCollection AddGoogleGemini(this IServiceCollection services)
        => services.AddGoogleGeminiMedia().AddGoogleGeminiChat();

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
