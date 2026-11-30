using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Embeddings;
using Lari.AI.Providers.ZAI.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Dependency injection entry points of the Z.ai provider. <see cref="AddZAI(IServiceCollection)"/> registers the <c>zai</c>
/// module descriptor, the operator host policy (<c>Lari:Providers:ZAI</c>), the options read from host configuration, the
/// <c>lari-zai</c> named <see cref="HttpClient"/> (no redirects), a chat client that is also the model provider, the pricing
/// provider and a keyed embedding generator.
/// </summary>
public static class ZAIServiceExtensions
{
    /// <summary>
    /// Registers Z.ai with an eagerly-supplied configuration — see the
    /// matching remarks on <c>OpenRouterServiceExtensions.AddOpenRouter</c>
    /// for why the parameterless <see cref="AddZAI(IServiceCollection)"/>
    /// overload is preferred for a tenant-aware host.
    /// </summary>
    public static IServiceCollection AddZAI(
        this IServiceCollection services,
        Action<ZAIOptions> configure)
    {
        services.AddZAI();
        services.PostConfigure(configure);
        return services;
    }

    /// <summary>
    /// Registers Z.ai with host-config–resolved options and a default
    /// <see cref="ZAIChatClient"/>, <see cref="IPricingProvider"/>, and
    /// embedding generator.  All values are populated from
    /// <c>IConfiguration</c> (environment/appsettings via the
    /// <c>Modules__zai__*</c> convention or legacy env vars).
    /// </summary>
    public static IServiceCollection AddZAI(this IServiceCollection services)
    {
        services.AddZAIModule();

        services.AddOptions<ZAIHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(ZAIHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
        });

        services.AddOptions<ZAIOptions>()
            .Configure<IConfiguration, IOptions<ZAIHostPolicy>>((options, configuration, hostPolicy) =>
            {
                options.ApiKey = ReadHostConfig(configuration, "zai", "ApiKey", "ZAI_API_KEY") ?? options.ApiKey;

                var model = ReadHostConfig(configuration, "zai", "Model", "ZAI_MODEL");
                if (!string.IsNullOrWhiteSpace(model))
                    options.Model = model.Trim();

                var embedModel = ReadHostConfig(configuration, "zai", "EmbedModel", null);
                if (!string.IsNullOrWhiteSpace(embedModel))
                    options.EmbeddingModel = embedModel.Trim();

                var baseUrl = ReadHostConfig(configuration, "zai", "BaseUrl", null);
                if (baseUrl is not null)
                {
                    // A host misconfiguration fails when the options are first resolved, naming the host.
                    ProviderEndpointPolicy.Validate(baseUrl, hostPolicy.Value.AllowedBaseHosts, "Z.AI");
                    options.BaseUrl = baseUrl;
                }
            });

        // The name is shared with the tenant factories. A redirect is never followed, so the key cannot be sent to
        // another host. The client carries no default headers: the API key is set per client by its owner.
        services.AddHttpClient(ZAIChatClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });

        services.AddTransient<ZAIChatClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ZAIOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(ZAIChatClientFactory.HttpClientName);
            return new ZAIChatClient(options, httpClient);
        });

        services.AddSingleton<IPricingProvider, ZAIPricingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ZAIOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(ZAIChatClientFactory.HttpClientName);
            return new ZAIPricingProvider(
                options,
                httpClient,
                sp.GetRequiredService<IConfiguration>());
        });

        services.AddTransient<IChatClient>(sp => sp.GetRequiredService<ZAIChatClient>());
        services.AddTransient<ILariModelProvider>(sp => sp.GetRequiredService<ZAIChatClient>());

        // Keyed only: the host default is chosen explicitly in Program.cs so
        // no provider ever becomes the default by registration order.
        services.AddKeyedTransient<IEmbeddingGenerator<string, Embedding<float>>>("zai", (sp, key) =>
        {
            var options = sp.GetRequiredService<IOptions<ZAIOptions>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(ZAIChatClientFactory.HttpClientName);
            return new ZAIEmbeddingGenerator(options, httpClient);
        });

        return services;
    }

    private static IServiceCollection AddZAIModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "zai", ModuleCategory.ModelProvider, "Z.ai")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API Key", "Z.ai API key from dashboard", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Model", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: true, IsSecret: false, DefaultValue: ZAIOptions.DefaultModel) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("EmbedModel", "Embedding Model", "Z.ai embedding model identifier (defaults to Model when unset)", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("BaseUrl", "Base URL", "Z.ai API base URL", IsRequired: false, IsSecret: false, DefaultValue: ZAIOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url }
            ]
        });

        services.AddSingleton<IChatClientFactory, ZAIChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, ZAIEmbeddingGeneratorFactory>();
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
