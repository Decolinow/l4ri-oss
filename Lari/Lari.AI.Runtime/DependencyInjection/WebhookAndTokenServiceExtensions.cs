using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Lari.AI.Runtime.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.DependencyInjection;

/// <summary>Registers personal access tokens and outbound webhooks.</summary>
public static class WebhookAndTokenServiceExtensions
{
    /// <summary>
    /// Registers <see cref="PersonalAccessTokenService"/> with an in-memory token store (a durable store registered earlier or later wins).
    /// Needs <c>IEffectiveAccessResolver</c> (registered by the access profile services).
    /// </summary>
    public static IServiceCollection AddLariPersonalAccessTokens(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IPersonalAccessTokenStore, InMemoryPersonalAccessTokenStore>();
        services.TryAddSingleton(new PersonalAccessTokenOptions());
        services.TryAddSingleton<PersonalAccessTokenService>();
        return services;
    }

    /// <summary>
    /// Registers outbound webhooks: <see cref="WebhookService"/>, the signing dispatcher and the background worker that delivers and retries,
    /// with an in-memory store (a durable store wins). Needs <c>ISecretEncryptionService</c> (the signing secret is stored encrypted) and the
    /// guarded outbound clients of the core tooling services. Settings are read from <c>Lari:Webhooks</c>.
    /// </summary>
    public static IServiceCollection AddLariWebhooks(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton<IWebhookStore, InMemoryWebhookStore>();
        services.TryAddSingleton(WebhookOptions.FromConfiguration(configuration));
        services.TryAddSingleton<WebhookEndpointValidator>(provider => new WebhookEndpointValidator(provider.GetRequiredService<WebhookOptions>()));
        services.TryAddSingleton<WebhookService>();
        services.TryAddSingleton<RunWebhookPublisher>();
        services.TryAddSingleton<WebhookDispatcher>();
        services.AddHostedService<WebhookDeliveryWorker>();
        return services;
    }
}
