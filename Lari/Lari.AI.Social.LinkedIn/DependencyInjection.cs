using Lari.AI.Social.Application;
using Lari.AI.Social.LinkedIn.Application;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lari.AI.Core.Shared.Http;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the LinkedIn adapter.</summary>
public static class LinkedInServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:linkedin</c>).</summary>
    public const string ModuleName = "linkedin";

    /// <summary>
    /// Registers the module descriptor, the options, the publish client and status adapter (typed HTTP clients that do not follow redirects and apply the options' own per-call timeout),
    /// the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:linkedin:*</c>, then from <c>LINKEDIN_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddLinkedIn(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.Social, "LinkedIn Pages", "Official LinkedIn UGC post adapter for governed content publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "LinkedIn API base URL.", false, false, "https://api.linkedin.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("ApiVersion", "API Version", "LinkedIn API version header.", false, false, "202401") { Type = ModuleParameterType.Enum, AllowedValues = [new("202401")], AllowCustomValue = true, ValidationPattern = @"^\d{4}(0[1-9]|1[0-2])$", FormatHint = "YYYYMM, for example 202401" },
                new ModuleParameterDefinition("AccessToken", "Access Token", "LinkedIn OAuth access token.", true, true),
                new ModuleParameterDefinition("AuthorUrn", "Author URN", "Organization or person URN that owns the page.", true, false),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one LinkedIn API call. Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds")
            ]
        });
        services.AddOptions<LinkedInOptions>().Configure<IConfiguration>((options, config) =>
        {
            options.ApiBaseUrl = Read(config, "ApiBaseUrl", "LINKEDIN_API_BASE_URL") ?? options.ApiBaseUrl;
            options.ApiVersion = Read(config, "ApiVersion", "LINKEDIN_API_VERSION") ?? options.ApiVersion;
            options.AccessToken = Read(config, "AccessToken", "LINKEDIN_ACCESS_TOKEN");
            options.AuthorUrn = Read(config, "AuthorUrn", "LINKEDIN_AUTHOR_URN");
            options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "LINKEDIN_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<LinkedInOptions>, LinkedInOptionsValidator>());
        services.AddHttpClient<ILinkedInClient, LinkedInApiClient>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<LinkedInOptions>>().Value.ApiBaseUrl);
            // The client applies LinkedInOptions.RequestTimeoutSeconds to every call with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddHttpClient<LinkedInPublishingStatusAdapter>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<LinkedInOptions>>().Value.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddContentPublishingStatusAdapter<LinkedInPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, LinkedInContentPublishingAdapter>());
        services.TryAddSingleton<IContentPublisher>(provider => new CompositeContentPublisher(provider.GetServices<IContentPublishingAdapter>()));
        return services;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];
}
