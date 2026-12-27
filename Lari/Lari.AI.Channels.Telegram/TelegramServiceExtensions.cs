using Lari.AI.Channels.Application;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.Telegram;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the Telegram channel adapter.</summary>
public static class TelegramServiceExtensions
{
    /// <summary>
    /// Registers the module descriptor, the options (<c>Modules:telegram:*</c>, then <c>TELEGRAM_*</c> variables), the Bot
    /// API client, the outbound adapter and the update receiver. It stays off until <c>Enabled</c> and a bot token are
    /// configured. Approving by reply also needs <c>AddLariChannelApprovals</c>.
    /// </summary>
    public static IServiceCollection AddTelegram(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor("telegram", ModuleCategory.Channels, "Telegram", "Telegram Bot API channel; off by default.")
        {
            Parameters =
            [
                ModuleParameterDefinition.HostOnly("Enabled", "Enabled", "Turns the channel on. Read from host configuration at start.", "false", ModuleParameterType.Bool),
                ModuleParameterDefinition.HostOnly("BotToken", "Bot token", "Token given by BotFather. The one saved on screen replaces the host configuration.", null, ModuleParameterType.Secret),
                ModuleParameterDefinition.HostOnly("WebhookUrl", "Webhook URL", "Public https address of the webhook; empty uses long polling.", null, ModuleParameterType.Url),
                ModuleParameterDefinition.HostOnly("WebhookSecret", "Webhook secret", "Secret Telegram sends back on every webhook call.", null, ModuleParameterType.Secret),
                ModuleParameterDefinition.HostOnly("TenantId", "Tenant ID", "Tenant the bot serves.", "default"),
                ModuleParameterDefinition.HostOnly("RouterAgentId", "Router agent ID", "Agent that answers linked senders.", null)
            ]
        });

        services.AddOptions<TelegramOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                string? Read(string name, string environmentName)
                    => config[$"Modules:telegram:{name}"] is { Length: > 0 } value ? value : config[environmentName];

                options.Enabled = bool.TryParse(Read("Enabled", "TELEGRAM_ENABLED"), out var enabled) && enabled;
                options.BotToken = Read("BotToken", "TELEGRAM_BOT_TOKEN")?.Trim();
                options.WebhookUrl = Read("WebhookUrl", "TELEGRAM_WEBHOOK_URL")?.Trim();
                options.WebhookSecret = Read("WebhookSecret", "TELEGRAM_WEBHOOK_SECRET")?.Trim();
                options.TenantId = Read("TenantId", "TELEGRAM_TENANT_ID") is { Length: > 0 } tenant ? tenant : options.TenantId;
                options.RouterAgentId = Guid.TryParse(Read("RouterAgentId", "TELEGRAM_ROUTER_AGENT_ID"), out var agent) ? agent : null;
                if (int.TryParse(Read("AgentRunTimeoutSeconds", "TELEGRAM_AGENT_RUN_TIMEOUT_SECONDS"), out var runSeconds))
                {
                    options.AgentRunTimeoutSeconds = runSeconds;
                }

                if (int.TryParse(Read("PollingTimeoutSeconds", "TELEGRAM_POLLING_TIMEOUT_SECONDS"), out var pollSeconds))
                {
                    options.PollingTimeoutSeconds = pollSeconds;
                }
            });

        // The token is in the request path: no request logs, no tracing of this client, no redirects.
        services.AddHttpClient<TelegramBotApiClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ActivityHeadersPropagator = null,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            })
            .RemoveAllLoggers();

        services.TryAddSingleton<TelegramChannelOutboundSender>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelOutboundAdapter, TelegramChannelOutboundSender>(
            provider => provider.GetRequiredService<TelegramChannelOutboundSender>()));
        services.TryAddSingleton<IChannelOutboundSender>(provider =>
        {
            var adapters = provider.GetServices<IChannelOutboundAdapter>().ToArray();
            return adapters.Length == 1 ? adapters[0] : new CompositeChannelOutboundSender(adapters);
        });
        services.TryAddSingleton<TelegramBotCredential>();
        services.TryAddSingleton<TelegramVoiceNoteEncoder>();
        services.TryAddSingleton<TelegramWebhookQueue>();
        services.TryAddSingleton<TelegramUpdateProcessor>();
        services.AddHostedService<TelegramUpdateService>();
        return services;
    }

    /// <summary>
    /// Maps the routes that save, remove and test the bot token (<c>lari.channels.manage</c>, bot's tenant only). No route
    /// returns it.
    /// </summary>
    public static IEndpointRouteBuilder MapTelegramAdmin(this IEndpointRouteBuilder endpoints, string path = "/api/admin/channels/telegram/bot")
    {
        var group = endpoints.MapGroup(path).RequireAuthorization(LariPermissions.ChannelsManage);
        group.MapGet("", TelegramAdminEndpoints.GetAsync);
        group.MapPut("", TelegramAdminEndpoints.PutAsync);
        group.MapDelete("", TelegramAdminEndpoints.DeleteAsync);
        group.MapPost("test", TelegramAdminEndpoints.TestAsync);
        return endpoints;
    }

    /// <summary>Maps the webhook <c>POST</c>; it answers 404 unless the channel is on with a webhook address and secret.</summary>
    public static IEndpointRouteBuilder MapTelegramWebhook(this IEndpointRouteBuilder endpoints, string path = "/webhooks/telegram")
    {
        endpoints.MapPost(path, TelegramWebhookEndpoint.HandleAsync).AllowAnonymous();
        return endpoints;
    }
}
