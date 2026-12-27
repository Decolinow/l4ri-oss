using Lari.AI.Social.Application;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the Facebook Page adapter.</summary>
public static class MetaServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:meta</c>).</summary>
    public const string ModuleName = "meta";

    /// <summary>
    /// Registers the module descriptor, the options, the Graph clients (publish, status and delete; typed HTTP clients that do not follow redirects), a process-local Reel session store,
    /// the <c>facebook.*</c> metadata validator, the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:meta:*</c>, then from <c>META_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddMeta(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Social,
            "Meta (Facebook)",
            "Official Graph API adapter for governed organic Facebook Page publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "Graph API base URL.", true, false, "https://graph.facebook.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("ApiVersion", "API Version", "Graph API version, for example v27.0.", false, false, MetaOptions.DefaultApiVersion) { Type = ModuleParameterType.Enum, AllowedValues = [new("v27.0"), new("v19.0")], AllowCustomValue = true, ValidationPattern = @"^[vV]?\d{1,3}\.\d{1,2}$", FormatHint = "vMAJOR.MINOR, for example v23.0" },
                new ModuleParameterDefinition("AccessToken", "Page Access Token", "Long-lived Facebook Page access token.", true, true),
                new ModuleParameterDefinition("PageId", "Page Id", "Facebook Page id to publish to.", true, false),
                new ModuleParameterDefinition("PhotoUploadMode", "Photo upload mode", "Auto (default): public URL when the storage has one, binary upload otherwise; Url; Binary.", false, false, "Auto") { Type = ModuleParameterType.Enum, AllowedValues = [new("Auto"), new("Url"), new("Binary")] },
                new ModuleParameterDefinition("ReelUploadViaFileUrl", "Reel upload by URL", "Ask Facebook to fetch a public file URL instead of streaming the Reel bytes.", false, false, "false") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ReelPollAttempts", "Reel poll attempts", "How many times the Reel status is read before the publish is reported as not ready.", false, false, "30") { Type = ModuleParameterType.Int, Min = 1 },
                new ModuleParameterDefinition("ReelPollIntervalSeconds", "Reel poll interval (s)", "Seconds between two reads of the Reel status.", false, false, "10") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                ModuleParameterDefinition.HostOnly("ReelUploadBaseUrl", "Reel upload base URL", "Base URL of the Reel upload host, used when the start call returns no usable upload URL. Read from host configuration at start.", "https://rupload.facebook.com", ModuleParameterType.Url),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one Graph API call (everything except the Reel and photo binary uploads). Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("ReelUploadTimeoutSeconds", "Reel upload timeout", "Time limit of the Reel binary upload. Read from host configuration at start.", "600", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("PhotoUploadTimeoutSeconds", "Photo upload timeout", "Time limit of the photo binary upload. Read from host configuration at start.", "120", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("MaxPhotoUploadBytes", "Max photo upload size", "Host-side safety cap on the size of a photo uploaded as binary (a host default, not a Meta limit). Read from host configuration at start.", "20971520", ModuleParameterType.Int, 1, 1073741824, "bytes"),
                new ModuleParameterDefinition("VideoUploadViaFileUrl", "Video upload by URL", "Ask Facebook to fetch a public file URL instead of streaming the bytes of a long video post.", false, false, "false") { Type = ModuleParameterType.Bool },
                ModuleParameterDefinition.HostOnly("VideoUploadTimeoutSeconds", "Video upload timeout", "Time limit of the long video binary upload. Read from host configuration at start.", "600", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("MaxVideoUploadBytes", "Max video upload size", "Host-side safety cap on the size of a long video uploaded as binary in one request (a host default, not a confirmed Meta limit). Read from host configuration at start.", "1073741824", ModuleParameterType.Int, 1, 1073741824, "bytes"),
                ModuleParameterDefinition.HostOnly("ReelSessionLifetimeHours", "Reel session lifetime", "Hours the Reel upload session is remembered for a retry. Read from host configuration at start.", "23", ModuleParameterType.Int, 1, 168, "hours")
            ]
        });

        services.AddOptions<MetaOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.ApiBaseUrl = Read(config, "ApiBaseUrl", "META_API_BASE_URL") ?? options.ApiBaseUrl;
                options.ApiVersion = Read(config, "ApiVersion", "META_API_VERSION") ?? options.ApiVersion;
                options.AccessToken = Read(config, "AccessToken", "META_ACCESS_TOKEN") ?? options.AccessToken;
                options.PageId = Read(config, "PageId", "META_PAGE_ID") ?? options.PageId;
                options.ReelUploadBaseUrl = Read(config, "ReelUploadBaseUrl", "META_REEL_UPLOAD_BASE_URL") ?? options.ReelUploadBaseUrl;
                options.ReelUploadViaFileUrl = OptionValues.ParseBool(Read(config, "ReelUploadViaFileUrl", "META_REEL_UPLOAD_VIA_FILE_URL")) ?? options.ReelUploadViaFileUrl;
                options.ReelPollAttempts = OptionValues.ParseInt(Read(config, "ReelPollAttempts", "META_REEL_POLL_ATTEMPTS")) ?? options.ReelPollAttempts;
                options.ReelPollIntervalSeconds = OptionValues.ParseInt(Read(config, "ReelPollIntervalSeconds", "META_REEL_POLL_INTERVAL_SECONDS")) ?? options.ReelPollIntervalSeconds;
                options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "META_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
                options.ReelUploadTimeoutSeconds = OptionValues.ParseInt(Read(config, "ReelUploadTimeoutSeconds", "META_REEL_UPLOAD_TIMEOUT_SECONDS")) ?? options.ReelUploadTimeoutSeconds;
                options.PhotoUploadMode = ParsePhotoUploadMode(Read(config, "PhotoUploadMode", "META_PHOTO_UPLOAD_MODE")) ?? options.PhotoUploadMode;
                options.MaxPhotoUploadBytes = OptionValues.ParseLong(Read(config, "MaxPhotoUploadBytes", "META_MAX_PHOTO_UPLOAD_BYTES")) ?? options.MaxPhotoUploadBytes;
                options.PhotoUploadTimeoutSeconds = OptionValues.ParseInt(Read(config, "PhotoUploadTimeoutSeconds", "META_PHOTO_UPLOAD_TIMEOUT_SECONDS")) ?? options.PhotoUploadTimeoutSeconds;
                options.VideoUploadViaFileUrl = OptionValues.ParseBool(Read(config, "VideoUploadViaFileUrl", "META_VIDEO_UPLOAD_VIA_FILE_URL")) ?? options.VideoUploadViaFileUrl;
                options.MaxVideoUploadBytes = OptionValues.ParseLong(Read(config, "MaxVideoUploadBytes", "META_MAX_VIDEO_UPLOAD_BYTES")) ?? options.MaxVideoUploadBytes;
                options.VideoUploadTimeoutSeconds = OptionValues.ParseInt(Read(config, "VideoUploadTimeoutSeconds", "META_VIDEO_UPLOAD_TIMEOUT_SECONDS")) ?? options.VideoUploadTimeoutSeconds;
                options.ReelSessionLifetimeHours = OptionValues.ParseInt(Read(config, "ReelSessionLifetimeHours", "META_REEL_SESSION_LIFETIME_HOURS")) ?? options.ReelSessionLifetimeHours;
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MetaOptions>, MetaOptionsValidator>());
        services.TryAddSingleton<IFacebookReelSessionStore, InMemoryFacebookReelSessionStore>();
        services.AddHttpClient<IMetaGraphClient, MetaGraphApiClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MetaOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            // The client applies MetaOptions.RequestTimeoutSeconds and ReelUploadTimeoutSeconds to every call with a linked
            // deadline; the Reel upload can outlast a single client-wide timeout.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(MetaHttpHandler.Create);
        services.AddHttpClient<MetaPublishingStatusAdapter>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MetaOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(MetaHttpHandler.Create);
        services.AddHttpClient<IFacebookPostDeleteClient, FacebookPostDeleteClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MetaOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            // The client applies MetaOptions.RequestTimeoutSeconds with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(MetaHttpHandler.Create);
        services.AddPlatformMetadataValidation();
        services.AddPlatformMetadataValidator<FacebookMetadataValidator>();
        services.AddContentPublishingStatusAdapter<MetaPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, MetaContentPublishingAdapter>());
        services.TryAddSingleton<IContentPublisher>(provider =>
        {
            var adapters = provider.GetServices<IContentPublishingAdapter>().ToArray();
            return new CompositeContentPublisher(adapters);
        });
        return services;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];

    /// <summary>An unrecognised value becomes an undefined mode so that options validation fails and names the key.</summary>
    private static FacebookPhotoUploadMode? ParsePhotoUploadMode(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? null
            : Enum.TryParse<FacebookPhotoUploadMode>(raw.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode)
                ? mode
                : (FacebookPhotoUploadMode)(-1);
}

/// <summary>The primary HTTP handler of the Facebook and Instagram clients: the access token must never follow a redirect.</summary>
internal static class MetaHttpHandler
{
    public static HttpMessageHandler Create() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };
}

/// <summary>Composition root of the Instagram adapter.</summary>
public static class InstagramServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:instagram</c>).</summary>
    public const string ModuleName = "instagram";

    /// <summary>
    /// Registers the module descriptor, the options, a process-local container store, the Instagram publish client and status adapter (typed HTTP clients that do not follow redirects),
    /// the publishing adapter and, when the host has none, a <see cref="CompositeContentPublisher"/> as <see cref="IContentPublisher"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:instagram:*</c>, then from <c>INSTAGRAM_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddInstagram(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Social,
            "Instagram",
            "Official Graph API adapter for governed Instagram organic publishing (feed and Reels).")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "Graph API base URL.", true, false, "https://graph.facebook.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("ApiVersion", "API Version", "Graph API version.", false, false, "v19.0") { Type = ModuleParameterType.Enum, AllowedValues = [new("v19.0"), new("v27.0")], AllowCustomValue = true, ValidationPattern = @"^[vV]?\d{1,3}\.\d{1,2}$", FormatHint = "vMAJOR.MINOR, for example v23.0" },
                new ModuleParameterDefinition("AccessToken", "Access Token", "Instagram-scoped access token (via a linked Facebook Page).", true, true),
                new ModuleParameterDefinition("IgUserId", "IG User Id", "Instagram Business/Creator account id to publish to.", true, false),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one Graph API call (container create, status read, publish). Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("ContainerPollAttempts", "Container poll attempts", "How many times the container status is checked before the publish is reported as not ready. Read from host configuration at start.", "30", ModuleParameterType.Int, 1, 1000),
                ModuleParameterDefinition.HostOnly("ContainerPollIntervalSeconds", "Container poll interval", "Seconds between two checks of a media container's processing status. Read from host configuration at start.", "10", ModuleParameterType.Int, 0, 3600, "seconds")
            ]
        });

        services.AddOptions<InstagramOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.ApiBaseUrl = Read(config, "ApiBaseUrl", "INSTAGRAM_API_BASE_URL") ?? options.ApiBaseUrl;
                options.ApiVersion = Read(config, "ApiVersion", "INSTAGRAM_API_VERSION") ?? options.ApiVersion;
                options.AccessToken = Read(config, "AccessToken", "INSTAGRAM_ACCESS_TOKEN") ?? options.AccessToken;
                options.IgUserId = Read(config, "IgUserId", "INSTAGRAM_IG_USER_ID") ?? options.IgUserId;
                options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "INSTAGRAM_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
                options.ContainerPollAttempts = OptionValues.ParseInt(Read(config, "ContainerPollAttempts", "INSTAGRAM_CONTAINER_POLL_ATTEMPTS")) ?? options.ContainerPollAttempts;
                options.ContainerPollIntervalSeconds = OptionValues.ParseInt(Read(config, "ContainerPollIntervalSeconds", "INSTAGRAM_CONTAINER_POLL_INTERVAL_SECONDS")) ?? options.ContainerPollIntervalSeconds;
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InstagramOptions>, InstagramOptionsValidator>());
        services.TryAddSingleton<IInstagramContainerStore, InMemoryInstagramContainerStore>();
        services.AddHttpClient<IInstagramClient, InstagramGraphApiClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<InstagramOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(MetaHttpHandler.Create);
        services.AddHttpClient<InstagramPublishingStatusAdapter>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<InstagramOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(MetaHttpHandler.Create);
        services.AddContentPublishingStatusAdapter<InstagramPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, InstagramContentPublishingAdapter>());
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
