using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.TikTok.Application;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Infrastructure;
using Lari.AI.Social.TikTok.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the TikTok adapter.</summary>
public static class TikTokServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:tiktok</c>).</summary>
    public const string ModuleName = "tiktok";

    /// <summary>
    /// Registers the module descriptor, the options, the publish client and status adapter (typed HTTP clients that do not follow redirects and apply the options' own per-call timeouts),
    /// the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:tiktok:*</c>, then from <c>TIKTOK_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddTikTok(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Social,
            "TikTok",
            "Official Content Posting API adapter for governed video publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "Content Posting API base URL.", true, false, "https://open.tiktokapis.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("AccessToken", "Access Token", "OAuth access token with video.publish scope.", true, true),
                new ModuleParameterDefinition("OpenId", "Open Id", "Optional and informational: TikTok identifies the creator by the access token, so this value is not sent.", false, false),
                new ModuleParameterDefinition("DefaultMode", "Default Mode", "Publish mode when the content sets none: inbox or direct.", false, false, "inbox") { Type = ModuleParameterType.Enum, AllowedValues = [new("inbox"), new("direct")] },
                ModuleParameterDefinition.HostOnly("ChunkSizeBytes", "Upload chunk size", "Size of each upload chunk. TikTok accepts 5 MB to 64 MB per chunk. Read from host configuration at start.", "10485760", ModuleParameterType.Int, 5L * 1024 * 1024, 64L * 1024 * 1024, "bytes"),
                ModuleParameterDefinition.HostOnly("IdempotencyKeyHonoured", "Idempotency key honoured", "True only when TikTok confirmed that the publish init honours the Idempotency-Key header; until then a transport failure after the init was sent is not retried. Read from host configuration at start.", "false", ModuleParameterType.Bool),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one API call that is not a chunk upload (init, creator info, status). Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("UploadTimeoutSeconds", "Upload timeout", "Time limit of one chunk upload PUT. Read from host configuration at start.", "300", ModuleParameterType.Int, 1, 3600, "seconds")
            ]
        });

        services.AddOptions<TikTokOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.ApiBaseUrl = Read(config, "ApiBaseUrl", "TIKTOK_API_BASE_URL") ?? options.ApiBaseUrl;
                options.AccessToken = Read(config, "AccessToken", "TIKTOK_ACCESS_TOKEN") ?? options.AccessToken;
                options.OpenId = Read(config, "OpenId", "TIKTOK_OPEN_ID") ?? options.OpenId;
                options.DefaultMode = Read(config, "DefaultMode", "TIKTOK_DEFAULT_MODE") ?? options.DefaultMode;
                options.ChunkSizeBytes = OptionValues.ParseLong(Read(config, "ChunkSizeBytes", "TIKTOK_CHUNK_SIZE_BYTES")) ?? options.ChunkSizeBytes;
                options.IdempotencyKeyHonoured = OptionValues.ParseBool(Read(config, "IdempotencyKeyHonoured", "TIKTOK_IDEMPOTENCY_KEY_HONOURED")) ?? options.IdempotencyKeyHonoured;
                options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "TIKTOK_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
                options.UploadTimeoutSeconds = OptionValues.ParseInt(Read(config, "UploadTimeoutSeconds", "TIKTOK_UPLOAD_TIMEOUT_SECONDS")) ?? options.UploadTimeoutSeconds;
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TikTokOptions>, TikTokOptionsValidator>());
        services.AddHttpClient<ITikTokClient, TikTokApiClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TikTokOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            // The client applies TikTokOptions.RequestTimeoutSeconds and UploadTimeoutSeconds to every call with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(provider => OutboundHttp.CreateResponseUrlHandler(
            new Uri(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TikTokOptions>>().Value.ApiBaseUrl)));
        services.AddHttpClient<TikTokPublishingStatusAdapter>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TikTokOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddContentPublishingStatusAdapter<TikTokPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, TikTokContentPublishingAdapter>());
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
