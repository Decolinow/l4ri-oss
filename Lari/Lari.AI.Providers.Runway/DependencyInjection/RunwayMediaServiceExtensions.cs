using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the Runway video provider (<see cref="AddRunwayMediaGeneration"/>).</summary>
public static class RunwayMediaServiceExtensions
{
    /// <summary>
    /// Registers the <c>runway-media</c> module. The download hosts are host policy
    /// (<c>Lari:Providers:Runway:DownloadHostAllowlist</c>, comma-separated or indexed; the tenant parameter can only
    /// narrow it), the API host list is host policy too (<c>Lari:Providers:Runway:AllowedBaseHosts</c>, default
    /// <c>api.dev.runwayml.com</c>; a tenant <c>BaseUrl</c> outside it is rejected) and <c>Lari:Providers:Runway:AllowPrivateDestinations</c> turns the connect-time destination guard off
    /// for a host behind a private egress proxy.
    /// </summary>
    public static IServiceCollection AddRunwayMediaGeneration(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor("runway-media", ModuleCategory.ModelProvider, "Runway Video Generation")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "Runway API key", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("BaseUrl", "Base URL", "Runway API base URL", IsRequired: false, IsSecret: false, DefaultValue: RunwayOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("Model", "Video model", "Runway video model", IsRequired: false, IsSecret: false, DefaultValue: RunwayOptions.DefaultModel) { Type = ModuleParameterType.Enum, AllowedValues = [new("gen4.5")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "video" },
                new ModuleParameterDefinition("ApiVersion", "API version", "Runway API version header", IsRequired: false, IsSecret: false, DefaultValue: RunwayOptions.DefaultApiVersion) { Type = ModuleParameterType.Enum, AllowedValues = [new("2024-11-06")], AllowCustomValue = true, ValidationPattern = @"^\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$", FormatHint = "YYYY-MM-DD" },
                new ModuleParameterDefinition("TimeoutSeconds", "Timeout", "Provider timeout", IsRequired: false, IsSecret: false, DefaultValue: "900") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("DownloadTimeoutSeconds", "Download timeout", "Timeout of the download of the finished video", IsRequired: false, IsSecret: false, DefaultValue: "300") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("PollIntervalSeconds", "Poll interval", "Task poll interval", IsRequired: false, IsSecret: false, DefaultValue: "5") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("MaxPollAttempts", "Poll attempts", "Maximum task polling attempts", IsRequired: false, IsSecret: false, DefaultValue: "180") { Type = ModuleParameterType.Int, Min = 1 },
                new ModuleParameterDefinition("DownloadHostAllowlist", "Download hosts", "Comma-separated hosts the output may be downloaded from; can only narrow the host operator list", IsRequired: false, IsSecret: false, DefaultValue: string.Join(",", RunwayOptions.DefaultDownloadHostAllowlist)) { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("MaxDownloadBytes", "Max download bytes", "Largest generated video downloaded, in bytes; can only lower the host ceiling", IsRequired: false, IsSecret: false, DefaultValue: RunwayOptions.DefaultMaxDownloadBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)) { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }
            ]
        });
        services.AddOptions<RunwayOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Modules:runway-media:ApiKey"]
                ?? configuration["RUNWAYML_API_SECRET"]
                ?? options.ApiKey;
            options.BaseUrl = configuration["Modules:runway-media:BaseUrl"] ?? options.BaseUrl;
            var baseHostsSection = configuration.GetSection("Lari:Providers:Runway:AllowedBaseHosts");
            options.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                configuration["Lari:Providers:Runway:AllowedBaseHosts"],
                baseHostsSection.GetChildren().Select(child => child.Value),
                options.AllowedBaseHosts);
            options.Model = configuration["Modules:runway-media:Model"] ?? options.Model;
            options.ApiVersion = configuration["Modules:runway-media:ApiVersion"] ?? options.ApiVersion;
            var section = configuration.GetSection("Lari:Providers:Runway:DownloadHostAllowlist");
            var hosts = SafeMediaHostPolicy.Parse(configuration["Lari:Providers:Runway:DownloadHostAllowlist"], section.GetChildren().Select(child => child.Value));
            if (hosts.Count > 0)
            {
                options.DownloadHostAllowlist = hosts;
            }
            // Host ceiling for the generated video download; a tenant value can only lower it.
            if (long.TryParse(configuration["Lari:Providers:Runway:MaxDownloadBytes"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var maxDownloadBytes)
                && maxDownloadBytes > 0)
            {
                options.MaxDownloadBytes = maxDownloadBytes;
            }
        });
        // The per-call timeout of the client (TimeoutSeconds, tenant-configurable) is the only limit.
        // Redirects are followed by hand and every connection refuses a private, loopback, link-local or metadata destination.
        services.AddHttpClient("lari-runway-media", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler())
            .ConfigurePrimaryHttpMessageHandler(provider => SafeMediaHttpHandler.Create(
                bool.TryParse(provider.GetService<IConfiguration>()?["Lari:Providers:Runway:AllowPrivateDestinations"], out var allow) && allow));
        services.AddSingleton<IVideoGenerationClientFactory, RunwayVideoGenerationClientFactory>();
        return services;
    }
}
