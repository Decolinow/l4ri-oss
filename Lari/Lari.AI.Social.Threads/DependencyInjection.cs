using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Threads.Application;
using Lari.AI.Social.Threads.Configuration;
using Lari.AI.Social.Threads.Infrastructure;
using Lari.AI.Social.Threads.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the Threads adapter.</summary>
public static class ThreadsServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:threads</c>).</summary>
    public const string ModuleName = "threads";

    /// <summary>Registers the module descriptor, options, client, status adapter, publishing adapter and, when the host has none, a composite publisher.</summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:threads:*</c>, then from <c>THREADS_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddThreads(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.Social, "Threads", "Official Threads API adapter for governed text and image publishing.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "Threads API base URL.", false, false, "https://graph.threads.net") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("AccessToken", "Access Token", "Threads OAuth access token.", true, true),
                new ModuleParameterDefinition("UserId", "User Id", "Numeric id of the Threads account that authors the posts.", true, false),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one Threads API call. Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds"),
                ModuleParameterDefinition.HostOnly("ContainerPollAttempts", "Status reads", "How many times the post status is read before giving up. Read from host configuration at start.", "10", ModuleParameterType.Int, 1, 100),
                ModuleParameterDefinition.HostOnly("ContainerPollIntervalSeconds", "Status pause", "Pause between status reads. Read from host configuration at start.", "3", ModuleParameterType.Int, 0, 60, "seconds")
            ]
        });
        services.AddOptions<ThreadsOptions>().Configure<IConfiguration>((options, config) =>
        {
            options.ApiBaseUrl = Read(config, "ApiBaseUrl", "THREADS_API_BASE_URL") ?? options.ApiBaseUrl;
            options.AccessToken = Read(config, "AccessToken", "THREADS_ACCESS_TOKEN");
            options.UserId = Read(config, "UserId", "THREADS_USER_ID");
            options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "THREADS_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
            options.ContainerPollAttempts = OptionValues.ParseInt(Read(config, "ContainerPollAttempts", "THREADS_CONTAINER_POLL_ATTEMPTS")) ?? options.ContainerPollAttempts;
            options.ContainerPollIntervalSeconds = OptionValues.ParseInt(Read(config, "ContainerPollIntervalSeconds", "THREADS_CONTAINER_POLL_INTERVAL_SECONDS")) ?? options.ContainerPollIntervalSeconds;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ThreadsOptions>, ThreadsOptionsValidator>());
        services.TryAddSingleton<IThreadsContainerStore>(_ => new InMemoryThreadsContainerStore());
        services.AddHttpClient<IThreadsClient, ThreadsApiClient>(Point).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddHttpClient<ThreadsPublishingStatusAdapter>(Point).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.AddContentPublishingStatusAdapter<ThreadsPublishingStatusAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentPublishingAdapter, ThreadsContentPublishingAdapter>());
        services.TryAddSingleton<IContentPublisher>(provider => new CompositeContentPublisher(provider.GetServices<IContentPublishingAdapter>()));
        return services;
    }

    private static void Point(IServiceProvider provider, HttpClient client)
    {
        client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<ThreadsOptions>>().Value.ApiBaseUrl);
        // Every call applies RequestTimeoutSeconds with a linked deadline.
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];
}
