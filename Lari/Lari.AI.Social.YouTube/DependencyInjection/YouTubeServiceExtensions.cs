using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Application;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Lari.AI.Social.YouTube.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lari.AI.Core.Shared.Http;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the YouTube adapter.</summary>
public static class YouTubeServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:youtube</c>).</summary>
    public const string ModuleName = "youtube";

    /// <summary>
    /// Registers the module descriptor, the options, the upload, delete and status clients (typed HTTP clients that do not follow redirects and apply the options' own per-call timeouts),
    /// the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:youtube:*</c>, then from <c>YOUTUBE_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddYouTube(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Social,
            "YouTube",
            "Official YouTube Data API v3 adapter for governed video publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "YouTube Data API base URL.", true, false, "https://www.googleapis.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("AccessToken", "Access Token", "OAuth access token with youtube.upload scope (publishing) and youtube.force-ssl scope (video deletion).", true, true),
                new ModuleParameterDefinition("PrivacyStatus", "Privacy Status", "Uploaded video privacy status (private, unlisted or public).", false, false, "private") { Type = ModuleParameterType.Enum, AllowedValues = [new("private"), new("unlisted"), new("public")] },
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one API call that is not the video upload (opening the upload session, a status read). Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("UploadTimeoutSeconds", "Upload timeout", "Time limit of the video upload (the single PUT that streams the file). Read from host configuration at start.", "300", ModuleParameterType.Int, 1, 3600, "seconds")
            ]
        });

        services.AddOptions<YouTubeOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.ApiBaseUrl = Read(config, "ApiBaseUrl", "YOUTUBE_API_BASE_URL") ?? options.ApiBaseUrl;
                options.AccessToken = Read(config, "AccessToken", "YOUTUBE_ACCESS_TOKEN") ?? options.AccessToken;
                options.PrivacyStatus = Read(config, "PrivacyStatus", "YOUTUBE_PRIVACY_STATUS") ?? options.PrivacyStatus;
                options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "YOUTUBE_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
                options.UploadTimeoutSeconds = OptionValues.ParseInt(Read(config, "UploadTimeoutSeconds", "YOUTUBE_UPLOAD_TIMEOUT_SECONDS")) ?? options.UploadTimeoutSeconds;
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<YouTubeOptions>, YouTubeOptionsValidator>());
        services.AddHttpClient<IYouTubeUploadClient, YouTubeDataApiUploadClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<YouTubeOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            // The client applies YouTubeOptions.RequestTimeoutSeconds and UploadTimeoutSeconds to every call with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddHttpClient<IYouTubeVideoDeleteClient, YouTubeDataApiVideoDeleteClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<YouTubeOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddHttpClient<YouTubePublishingStatusAdapter>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<YouTubeOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddContentPublishingStatusAdapter<YouTubePublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, YouTubeContentPublishingAdapter>());
        services.TryAddSingleton<IContentPublisher>(provider =>
        {
            var adapters = provider.GetServices<IContentPublishingAdapter>().ToArray();
            return new CompositeContentPublisher(adapters);
        });
        return services;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];
}
