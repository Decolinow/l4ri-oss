using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.AI.Providers.OpenRouter.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Dependency injection entry points of the OpenRouter provider. <see cref="AddOpenRouter(IServiceCollection)"/> registers the
/// <c>openrouter</c> module descriptor, the operator host policy (<c>Lari:Providers:OpenRouter</c>), the options read from host
/// configuration, the <c>lari-openrouter</c> named <see cref="HttpClient"/> (no redirects), a chat client, the pricing provider and a keyed
/// embedding generator.
/// </summary>
public static class OpenRouterServiceExtensions
{
    private const string ObsoleteDefaultModel = "google/gemini-2.0-flash-exp:free";

    /// <summary>
    /// Registers OpenRouter with an eagerly-supplied configuration —
    /// <paramref name="configure"/> runs once at registration time and its
    /// result backs a single, host-wide <see cref="OpenRouterChatClient"/>/
    /// <see cref="IPricingProvider"/> pair. Prefer the parameterless
    /// <see cref="AddOpenRouter(IServiceCollection)"/> overload for a host
    /// that resolves configuration per tenant through
    /// <c>TenantAwareChatClientProvider</c> — that
    /// overload needs no value at registration time at all.
    /// </summary>
    public static IServiceCollection AddOpenRouter(
        this IServiceCollection services,
        Action<OpenRouterOptions> configure)
    {
        services.AddOpenRouter();
        services.PostConfigure(configure);
        return services;
    }

    /// <summary>
    /// Registers OpenRouter with host-config–resolved options and a default
    /// <see cref="OpenRouterChatClient"/>, <see cref="IPricingProvider"/>, and
    /// keyed embedding generator. Hosts that want OpenRouter as their host-wide
    /// default can also call <see cref="AddOpenRouterDefaultEmbeddingGenerator"/>.
    /// All values are populated from
    /// <c>IConfiguration</c> (environment/appsettings via the
    /// <c>Modules__openrouter__*</c> convention or legacy env vars), so the
    /// only setup needed is <c>services.AddOpenRouter()</c>.
    /// </summary>
    public static IServiceCollection AddOpenRouter(this IServiceCollection services)
    {
        services.AddOpenRouterModule();

        services.AddOptions<OpenRouterHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(OpenRouterHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
        });

        services.AddOptions<OpenRouterOptions>()
            .Configure<IConfiguration, IOptions<OpenRouterHostPolicy>>((options, configuration, hostPolicy) =>
            {
                options.ApiKey = ReadHostConfig(configuration, "openrouter", "ApiKey", "OPENROUTER_API_KEY") ?? options.ApiKey;

                var configuredModel = ReadHostConfig(configuration, "openrouter", "Model", "OPENROUTER_MODEL");
                options.Model =
                    string.IsNullOrWhiteSpace(configuredModel) ||
                    configuredModel.Equals(ObsoleteDefaultModel, StringComparison.OrdinalIgnoreCase)
                        ? OpenRouterOptions.DefaultModel
                        : configuredModel.Trim();

                var configuredEmbedModel = ReadHostConfig(configuration, "openrouter", "EmbedModel", "OPENROUTER_EMBED_MODEL");
                options.EmbedModel =
                    string.IsNullOrWhiteSpace(configuredEmbedModel) ||
                    configuredEmbedModel.Equals(ObsoleteDefaultModel, StringComparison.OrdinalIgnoreCase)
                        ? OpenRouterOptions.DefaultEmbedModel
                        : configuredEmbedModel.Trim();

                var baseUrl = ReadHostConfig(configuration, "openrouter", "BaseUrl", null);
                if (baseUrl is not null)
                {
                    // A host misconfiguration fails when the options are first resolved, naming the host.
                    ProviderEndpointPolicy.Validate(baseUrl, hostPolicy.Value.AllowedBaseHosts, "OpenRouter");
                    options.BaseUrl = baseUrl;
                }

                var timeoutSeconds = ReadHostConfig(configuration, "openrouter", "TimeoutSeconds", null);
                if (int.TryParse(timeoutSeconds, out var parsedTimeoutSeconds)
                    && parsedTimeoutSeconds is > 0 and <= 3600)
                {
                    options.TimeoutSeconds = parsedTimeoutSeconds;
                }
            });

        // The name is shared with the tenant factories. A redirect is never followed, so the key cannot be sent to
        // another host. The client carries no default headers: the API key is set per client by its owner.
        services.AddHttpClient(OpenRouterChatClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });

        services.AddTransient<OpenRouterChatClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OpenRouterOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(OpenRouterChatClientFactory.HttpClientName);
            return new OpenRouterChatClient(options, httpClient);
        });

        services.AddSingleton<IPricingProvider, OpenRouterPricingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OpenRouterOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(OpenRouterChatClientFactory.HttpClientName);
            return new OpenRouterPricingProvider(options, httpClient);
        });

        // Keep provider selection keyed. The host opts into an unkeyed default
        // explicitly through AddOpenRouterDefaultEmbeddingGenerator, so another
        // provider never becomes the default by registration order.
        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("openrouter", (sp, key) =>
        {
            var options = sp.GetRequiredService<IOptions<OpenRouterOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(OpenRouterChatClientFactory.HttpClientName);
            return new OpenRouterEmbeddingGenerator(options, httpClient);
        });

        return services;
    }

    /// <summary>
    /// Registers OpenRouter as the host-wide default embedding generator when its API key is
    /// configured, otherwise using the fallback supplied by the host. Call after
    /// <see cref="AddOpenRouter(IServiceCollection)"/>.
    /// </summary>
    public static IServiceCollection AddOpenRouterDefaultEmbeddingGenerator(
        this IServiceCollection services,
        Func<IServiceProvider, IEmbeddingGenerator<string, Embedding<float>>> unconfiguredFallbackFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(unconfiguredFallbackFactory);

        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<OpenRouterOptions>>().Value;
            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                return unconfiguredFallbackFactory(provider);
            }

            var httpClient = provider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(OpenRouterChatClientFactory.HttpClientName);
            return new OpenRouterEmbeddingGenerator(options, httpClient);
        });

        return services;
    }

    private static IServiceCollection AddOpenRouterModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "openrouter", ModuleCategory.ModelProvider, "OpenRouter")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API Key", "OpenRouter API key from https://openrouter.ai/keys", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Model", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none. Example: openai/gpt-4o-mini.", IsRequired: true, IsSecret: false, DefaultValue: OpenRouterOptions.DefaultModel) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("EmbedModel", "Embedding Model", "OpenRouter embedding model identifier", IsRequired: false, IsSecret: false, DefaultValue: OpenRouterOptions.DefaultEmbedModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("openai/text-embedding-3-small"), new("openai/text-embedding-3-large"), new("openai/text-embedding-ada-002")], AllowCustomValue = true },
                new ModuleParameterDefinition("BaseUrl", "Base URL", "OpenRouter API base URL", IsRequired: false, IsSecret: false, DefaultValue: OpenRouterOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("TimeoutSeconds", "Request timeout (seconds)", "Maximum time to wait for a provider request. Local inference may need a longer timeout.", IsRequired: false, IsSecret: false, DefaultValue: "600") { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 1, Max = 3600, Unit = "seconds" },
                new ModuleParameterDefinition("SiteName", "Site Name", "Optional site name sent in X-Title header for leaderboard attribution", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("SiteUrl", "Site URL", "Optional site URL sent in HTTP-Referer header for leaderboard attribution", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Url }
            ]
        });

        services.AddSingleton<IChatClientFactory, OpenRouterChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, OpenRouterEmbeddingGeneratorFactory>();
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
