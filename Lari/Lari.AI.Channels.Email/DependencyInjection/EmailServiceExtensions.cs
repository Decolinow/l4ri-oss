using Lari.AI.Channels.Application;
using Lari.AI.Channels.Email.Application;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Infrastructure;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Configuration;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the email channel adapter.</summary>
public static class EmailServiceExtensions
{
    /// <summary>Module name and configuration section (<c>Modules:email</c>).</summary>
    public const string ModuleName = "email";

    /// <summary>
    /// Registers the module descriptor, the options, the provider client (a typed HTTP client that does not follow redirects and applies the options' own timeout) and the email adapter.
    /// When the host has no <see cref="IChannelOutboundSender"/>, registers the single adapter or, with several adapters, a <see cref="CompositeChannelOutboundSender"/>.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration; keys are read from <c>Modules:email:*</c>, then from <c>EMAIL_*</c> variables.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddEmail(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Channels,
            "Email",
            "Official provider API adapter for governed outbound email.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Provider", "Provider", "Official email provider name.", false, false, "sendgrid") { Type = ModuleParameterType.Enum, AllowedValues = [new("sendgrid")] },
                new ModuleParameterDefinition("ApiBaseUrl", "API Base URL", "Official provider API base URL.", true, false, "https://api.sendgrid.com") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("ApiKey", "API Key", "Official provider API key.", true, true),
                new ModuleParameterDefinition("FromAddress", "Verified From Address", "Verified sender address.", true, false),
                new ModuleParameterDefinition("FromName", "From Name", "Display name for outbound email.", false, false, "LARI"),
                new ModuleParameterDefinition("DefaultSubject", "Default Subject", "Subject used when a draft does not carry a subject.", false, false, "A message from LARI"),
                ModuleParameterDefinition.HostOnly("MaxMessageCharacters", "Max message characters", "Longest outbound message body, in characters. Read from host configuration at start.", "4000", ModuleParameterType.Int, 1, 100000),
                ModuleParameterDefinition.HostOnly("RequestTimeoutSeconds", "Request timeout", "Time limit of one provider API call. Read from host configuration at start.", "15", ModuleParameterType.Int, 1, 3600, "seconds")
            ]
        });

        services.AddOptions<EmailOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.Provider = Read(config, "Provider", "EMAIL_PROVIDER") ?? options.Provider;
                options.ApiBaseUrl = Read(config, "ApiBaseUrl", "EMAIL_API_BASE_URL") ?? options.ApiBaseUrl;
                options.ApiKey = Read(config, "ApiKey", "EMAIL_API_KEY") ?? options.ApiKey;
                options.FromAddress = Read(config, "FromAddress", "EMAIL_FROM_ADDRESS") ?? options.FromAddress;
                options.FromName = Read(config, "FromName", "EMAIL_FROM_NAME") ?? options.FromName;
                options.DefaultSubject = Read(config, "DefaultSubject", "EMAIL_DEFAULT_SUBJECT") ?? options.DefaultSubject;
                options.MaxMessageCharacters = OptionValues.ParseInt(Read(config, "MaxMessageCharacters", "EMAIL_MAX_MESSAGE_CHARACTERS")) ?? options.MaxMessageCharacters;
                options.RequestTimeoutSeconds = OptionValues.ParseInt(Read(config, "RequestTimeoutSeconds", "EMAIL_REQUEST_TIMEOUT_SECONDS")) ?? options.RequestTimeoutSeconds;
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>());
        services.AddHttpClient<IEmailProviderClient, SendGridEmailProviderClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<EmailOptions>>().Value;
            client.BaseAddress = new Uri(options.ApiBaseUrl);
            // The client applies EmailOptions.RequestTimeoutSeconds to the send with a linked deadline.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(OutboundHttp.CreateNoRedirectHandler);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelOutboundAdapter, EmailChannelOutboundSender>());

        // Opt in: naming the console address lets password links go by e-mail (the administrator's invite and self-service recovery).
        if (Read(configuration, "ConsolePublicUrl", "EMAIL_CONSOLE_PUBLIC_URL") is { } consoleUrl
            && Uri.TryCreate(consoleUrl, UriKind.Absolute, out var console) && console.Scheme is "https" or "http"
            && !string.IsNullOrWhiteSpace(Read(configuration, "ApiKey", "EMAIL_API_KEY"))
            && !string.IsNullOrWhiteSpace(Read(configuration, "FromAddress", "EMAIL_FROM_ADDRESS")))
        {
            services.TryAddTransient<Lari.AI.Core.Identity.Ports.IPasswordResetNotifier>(provider => new EmailPasswordResetNotifier(
                provider.GetRequiredService<IEmailProviderClient>(),
                provider.GetRequiredService<IOptions<EmailOptions>>(),
                consoleUrl));
        }
        services.TryAddSingleton<IChannelOutboundSender>(provider =>
        {
            var adapters = provider.GetServices<IChannelOutboundAdapter>().ToArray();
            return adapters.Length == 1
                ? adapters[0]
                : new CompositeChannelOutboundSender(adapters);
        });
        return services;
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] ?? configuration[environmentName];
}
