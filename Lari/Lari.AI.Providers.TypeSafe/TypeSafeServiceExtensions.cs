using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Providers.TypeSafe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the TypeSafe adapter.</summary>
public static class TypeSafeServiceExtensions
{
    /// <summary>
    /// Adds Jev as the decision model of the guardrails. Nothing is sent to TypeSafe until a guardrail policy enables the decision-model
    /// layer (<c>Lari:Guardrails:DecisionModel:Enabled</c>).
    /// </summary>
    public static IServiceCollection AddTypeSafeGuardrails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<TypeSafeOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Lari:Providers:TypeSafe:ApiKey"] ?? configuration["TYPESAFE_API_KEY"] ?? options.ApiKey;
            options.BaseUrl = configuration["Lari:Providers:TypeSafe:BaseUrl"] ?? options.BaseUrl;
            options.ModelId = configuration["Lari:Providers:TypeSafe:ModelId"] ?? options.ModelId;
        });
        // No redirects: the key and the text go to the configured host only.
        services.AddHttpClient(JevGuardrailDecisionModel.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IGuardrailDecisionModel>(provider => new JevGuardrailDecisionModel(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(JevGuardrailDecisionModel.HttpClientName),
            provider.GetRequiredService<IOptions<TypeSafeOptions>>(),
            provider.GetService<ITypeSafeApiKeyProvider>()));
        return services;
    }
}
