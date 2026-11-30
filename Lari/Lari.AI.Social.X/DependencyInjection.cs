using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.X.Application;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Infrastructure;
using Lari.AI.Social.X.Ports;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the X adapter.</summary>
public static class XServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:x</c>).</summary>
    public const string ModuleName = "x";

    /// <summary>
    /// Registers the module descriptor, the options, the publish client and status adapter (typed HTTP clients that do not follow redirects and apply the options' own per-call timeout),
    /// the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:x:*</c>, then from <c>X_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddX(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.Social, "X", "Official X API v2 adapter for governed content publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "X API base URL.", false, false, "https://api.x.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("BearerToken", "Bearer Token", "X API bearer token.", true, true),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one X API call. Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds")
            ]
        });
        services.AddOptions<XOptions>().Configure<IConfiguration>((options, config) =>
        {
            options.ApiBaseUrl = Read(config, "ApiBaseUrl", "X_API_BASE_URL") ?? options.ApiBaseUrl;
            options.BearerToken = Read(config, "BearerToken", "X_BEARER_TOKEN");
            options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "X_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<XOptions>, XOptionsValidator>());
        services.AddHttpClient<IXClient, XApiClient>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<XOptions>>().Value.ApiBaseUrl);
            // The client applies XOptions.RequestTimeoutSeconds to every call with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddHttpClient<XPublishingStatusAdapter>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<XOptions>>().Value.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddContentPublishingStatusAdapter<XPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, XContentPublishingAdapter>());
        services.TryAddSingleton<IContentPublisher>(provider => new CompositeContentPublisher(provider.GetServices<IContentPublishingAdapter>()));
        return services;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];
}
