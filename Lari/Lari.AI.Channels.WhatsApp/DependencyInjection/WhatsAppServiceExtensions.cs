using Lari.AI.Core.Shared.Http;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Channels.WhatsApp.Ports;
using Lari.AI.Channels.WhatsApp.Webhooks;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Storage.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the WhatsApp channel adapter. Registers the module
/// descriptor, host configuration, webhook inbox, inbound normalizer, Graph
/// API client, the worker pipeline (inbox drain, conversation resolution,
/// agent execution, outbox store/dispatch, 24-hour window policy, status
/// processing), and the webhook endpoints — self-registration from the
/// package's own extension, per the module conventions in the module contract.
/// </summary>
public static class WhatsAppServiceExtensions
{
    /// <summary>The ASP.NET Core category that logs "Request starting" with the full URL, query string included.</summary>
    internal const string HostRequestLogCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>
    /// Registers the WhatsApp channel: options (from <c>Modules:whatsapp:*</c> with <c>WHATSAPP_*</c> environment fallbacks), the endpoint policy
    /// (<c>Lari:Providers:WhatsApp</c>) validated at start-up, the Graph API client, the inbox/outbox/processed-event stores, the worker pipeline and the module descriptor.
    /// </summary>
    /// <remarks>
    /// The stores are in-memory unless <c>StoreMode</c> is <c>Blob</c>, which selects the blob-backed stores and the outbox retention service.
    /// A host-registered <c>IChannelOutboundSender</c> is kept; otherwise the single WhatsApp adapter, or a composite of all adapters, is registered.
    /// Also raises the minimum level of the ASP.NET Core hosting request log to Warning because the verify token travels in the query string.
    /// </remarks>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration, used here to choose the store mode.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddWhatsApp(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddWhatsAppModule();
        services.AddWhatsAppPrivacy();

        // The verification request carries the verify token in its query string (hub.verify_token), and the web
        // host's request log writes the full URL at Information before any middleware can intercept it. Keep that
        // category at Warning; a host that wants the request log back adds its own AddFilter after AddWhatsApp.
        services.AddLogging(logging => logging.AddFilter(HostRequestLogCategory, LogLevel.Warning));

        services.AddOptions<WhatsAppOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                options.Mode =
                    Enum.TryParse<WhatsAppMode>(ReadHostConfig(config, "Mode", "WHATSAPP_MODE"), ignoreCase: true, out var mode)
                        ? mode
                        : options.Mode;
                options.GraphApiVersion =
                    ReadHostConfig(config, "GraphApiVersion", "WHATSAPP_GRAPH_API_VERSION")
                    ?? options.GraphApiVersion;
                options.GraphApiBaseUrl =
                    ReadHostConfig(config, "GraphApiBaseUrl", "WHATSAPP_GRAPH_API_BASE_URL")
                    ?? options.GraphApiBaseUrl;
                options.RequestTimeoutSeconds =
                    ReadHostConfig(config, "RequestTimeoutSeconds", "WHATSAPP_REQUEST_TIMEOUT_SECONDS") is { } timeoutSeconds
                    && int.TryParse(timeoutSeconds, out var requestTimeout)
                        ? requestTimeout
                        : options.RequestTimeoutSeconds;
                options.VerifyToken =
                    ReadHostConfig(config, "VerifyToken", "WHATSAPP_VERIFY_TOKEN")
                    ?? options.VerifyToken;
                options.AppSecret =
                    ReadHostConfig(config, "AppSecret", "WHATSAPP_APP_SECRET")
                    ?? options.AppSecret;
                options.AccessToken =
                    ReadHostConfig(config, "AccessToken", "WHATSAPP_ACCESS_TOKEN")
                    ?? options.AccessToken;
                options.WabaId =
                    ReadHostConfig(config, "WabaId", "WHATSAPP_WABA_ID")
                    ?? options.WabaId;
                options.PhoneNumberId =
                    ReadHostConfig(config, "PhoneNumberId", "WHATSAPP_PHONE_NUMBER_ID")
                    ?? options.PhoneNumberId;
                options.RouterAgentId =
                    ReadHostConfig(config, "RouterAgentId", "WHATSAPP_ROUTER_AGENT_ID") is { } routerAgentId
                    && Guid.TryParse(routerAgentId, out var agentId)
                        ? agentId
                        : options.RouterAgentId;
                options.TenantId =
                    ReadHostConfig(config, "TenantId", "WHATSAPP_TENANT_ID")
                    ?? options.TenantId;
                options.HandoffCommands =
                    ReadHostConfig(config, "HandoffCommands", "WHATSAPP_HANDOFF_COMMANDS") is { } commands
                    && commands.Split(',').Where(c => !string.IsNullOrWhiteSpace(c)).ToArray() is { Length: > 0 } parsed
                        ? parsed
                        : options.HandoffCommands;
                options.MaxOutboxAttempts =
                    ReadHostConfig(config, "MaxOutboxAttempts", "WHATSAPP_MAX_OUTBOX_ATTEMPTS") is { } outboxAttempts
                    && int.TryParse(outboxAttempts, out var maxOutboxAttempts)
                        ? maxOutboxAttempts
                        : options.MaxOutboxAttempts;
                options.InboxMaxAttempts =
                    ReadHostConfig(config, "InboxMaxAttempts", "WHATSAPP_INBOX_MAX_ATTEMPTS") is { } inboxAttempts
                    && int.TryParse(inboxAttempts, out var maxInboxAttempts)
                        ? maxInboxAttempts
                        : options.InboxMaxAttempts;
                options.InboxBatchSize =
                    ReadHostConfig(config, "InboxBatchSize", "WHATSAPP_INBOX_BATCH_SIZE") is { } inboxBatch
                    && int.TryParse(inboxBatch, out var inboxBatchSize)
                        ? inboxBatchSize
                        : options.InboxBatchSize;
                options.OutboxBatchSize =
                    ReadHostConfig(config, "OutboxBatchSize", "WHATSAPP_OUTBOX_BATCH_SIZE") is { } outboxBatch
                    && int.TryParse(outboxBatch, out var outboxBatchSize)
                        ? outboxBatchSize
                        : options.OutboxBatchSize;
                options.HoldRetryDelay =
                    ReadHostConfig(config, "HoldRetryDelaySeconds", "WHATSAPP_HOLD_RETRY_DELAY_SECONDS") is { } holdSeconds
                    && int.TryParse(holdSeconds, out var holdDelay)
                        ? TimeSpan.FromSeconds(holdDelay)
                        : options.HoldRetryDelay;
                options.WorkerPollingInterval =
                    ReadHostConfig(config, "WorkerPollingIntervalSeconds", "WHATSAPP_WORKER_POLLING_INTERVAL_SECONDS") is { } pollingSeconds
                    && int.TryParse(pollingSeconds, out var pollingInterval)
                        ? TimeSpan.FromSeconds(pollingInterval)
                        : options.WorkerPollingInterval;
                options.DebounceWindow =
                    ReadHostConfig(config, "DebounceWindowSeconds", "WHATSAPP_DEBOUNCE_WINDOW_SECONDS") is { } debounceSeconds
                    && int.TryParse(debounceSeconds, out var debounceWindow)
                        ? TimeSpan.FromSeconds(debounceWindow)
                        : options.DebounceWindow;
                options.AgentRunTimeout =
                    ReadHostConfig(config, "AgentRunTimeoutSeconds", "WHATSAPP_AGENT_RUN_TIMEOUT_SECONDS") is { } agentTimeoutSeconds
                    && int.TryParse(agentTimeoutSeconds, out var agentRunTimeout)
                        ? TimeSpan.FromSeconds(agentRunTimeout)
                        : options.AgentRunTimeout;
                options.AgentTimeoutMessage =
                    ReadHostConfig(config, "AgentTimeoutMessage", "WHATSAPP_AGENT_TIMEOUT_MESSAGE")
                    ?? options.AgentTimeoutMessage;
                options.AgentFailureMessage =
                    ReadHostConfig(config, "AgentFailureMessage", "WHATSAPP_AGENT_FAILURE_MESSAGE")
                    ?? options.AgentFailureMessage;
                options.ApprovalRequiredMessage =
                    ReadHostConfig(config, "ApprovalRequiredMessage", "WHATSAPP_APPROVAL_REQUIRED_MESSAGE")
                    ?? options.ApprovalRequiredMessage;
                options.UserQuestionsEnabled =
                    ReadHostConfig(config, "UserQuestionsEnabled", "WHATSAPP_USER_QUESTIONS_ENABLED") is { } questionsFlag
                    && bool.TryParse(questionsFlag, out var questionsEnabled)
                        ? questionsEnabled
                        : options.UserQuestionsEnabled;
                options.UserQuestionChoiceHint =
                    ReadHostConfig(config, "UserQuestionChoiceHint", "WHATSAPP_USER_QUESTION_CHOICE_HINT")
                    ?? options.UserQuestionChoiceHint;
                options.UserQuestionMultiChoiceHint =
                    ReadHostConfig(config, "UserQuestionMultiChoiceHint", "WHATSAPP_USER_QUESTION_MULTI_CHOICE_HINT")
                    ?? options.UserQuestionMultiChoiceHint;
                options.UserQuestionLinesHint =
                    ReadHostConfig(config, "UserQuestionLinesHint", "WHATSAPP_USER_QUESTION_LINES_HINT")
                    ?? options.UserQuestionLinesHint;
                options.MaxInboundPayloadBytes =
                    ReadHostConfig(config, "MaxInboundPayloadBytes", "WHATSAPP_MAX_INBOUND_PAYLOAD_BYTES") is { } maxBytes
                    && int.TryParse(maxBytes, out var maxInboundBytes)
                        ? maxInboundBytes
                        : options.MaxInboundPayloadBytes;
                options.DefaultTemplateLanguage =
                    ReadHostConfig(config, "DefaultTemplateLanguage", "WHATSAPP_DEFAULT_TEMPLATE_LANGUAGE")
                    ?? options.DefaultTemplateLanguage;
                options.MaxMediaSizeBytes =
                    ReadHostConfig(config, "MaxMediaSizeBytes", "WHATSAPP_MAX_MEDIA_SIZE_BYTES") is { } maxMediaBytes
                    && long.TryParse(maxMediaBytes, out var maxMediaSize)
                        ? maxMediaSize
                        : options.MaxMediaSizeBytes;
                options.StoreMode =
                    ReadHostConfig(config, "StoreMode", "WHATSAPP_STORE_MODE") is { } storeMode
                    && Enum.TryParse<WhatsAppStoreMode>(storeMode, ignoreCase: true, out var parsedStoreMode)
                        ? parsedStoreMode
                        : options.StoreMode;
            });

        services.AddOptions<WhatsAppHostPolicy>().Configure<IConfiguration>((policy, config) =>
        {
            var section = config.GetSection(WhatsAppHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.AllowInsecureLoopback =
                bool.TryParse(section["AllowInsecureLoopback"], out var allowInsecureLoopback)
                    ? allowInsecureLoopback
                    : policy.AllowInsecureLoopback;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WhatsAppOptions>, WhatsAppGraphEndpointValidator>());
        services.AddOptionsWithValidateOnStart<WhatsAppOptions>();

        // The endpoint is validated when the client is created, before any request can carry the access token.
        services.AddHttpClient<WhatsAppCloudApiClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
            client.BaseAddress = WhatsAppGraphEndpoint.ResolveBaseAddress(
                options, provider.GetRequiredService<IOptions<WhatsAppHostPolicy>>().Value);
            client.Timeout = WhatsAppGraphEndpoint.ResolveTimeout(options);
        }).ConfigurePrimaryHttpMessageHandler(provider =>
        {
            // The media URL comes from a Graph response. Redirects are followed, and each new connection is judged again.
            var handler = OutboundHttp.CreateResponseUrlHandler(WhatsAppGraphEndpoint.ResolveBaseAddress(
                provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value,
                provider.GetRequiredService<IOptions<WhatsAppHostPolicy>>().Value));
            handler.AllowAutoRedirect = true;
            return handler;
        });

        services.AddSingleton(TimeProvider.System);

        var storeMode =
            ReadHostConfig(configuration, "StoreMode", "WHATSAPP_STORE_MODE") is { } configuredStoreMode
            && Enum.TryParse<WhatsAppStoreMode>(configuredStoreMode, ignoreCase: true, out var parsedMode)
                ? parsedMode
                : WhatsAppStoreMode.Memory;

        if (storeMode == WhatsAppStoreMode.Blob)
        {
            services.AddSingleton<WhatsAppBlobStorageAccessor>();
            services.AddSingleton<BlobWhatsAppWebhookInbox>();
            services.AddSingleton<IWhatsAppWebhookInbox>(provider =>
                provider.GetRequiredService<BlobWhatsAppWebhookInbox>());
            services.AddSingleton<IWhatsAppInboxStore>(provider =>
                provider.GetRequiredService<BlobWhatsAppWebhookInbox>());
            services.AddSingleton<IWhatsAppProcessedEventStore, BlobWhatsAppProcessedEventStore>();
            services.AddSingleton<IChannelOutboxStore, BlobChannelOutboxStore>();
            services.AddHostedService<WhatsAppOutboxRetentionService>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRetentionSettingSource, WhatsAppOutboxRetentionSource>());
        }
        else
        {
            services.AddSingleton<InMemoryWhatsAppWebhookInbox>();
            services.AddSingleton<IWhatsAppWebhookInbox>(provider =>
                provider.GetRequiredService<InMemoryWhatsAppWebhookInbox>());
            services.AddSingleton<IWhatsAppInboxStore>(provider =>
                provider.GetRequiredService<InMemoryWhatsAppWebhookInbox>());
            services.AddSingleton<IWhatsAppProcessedEventStore, InMemoryWhatsAppProcessedEventStore>();
            services.AddSingleton<IChannelOutboxStore, InMemoryChannelOutboxStore>();
        }

        services.AddSingleton<IChannelOutboxDeliveryPolicy, ServiceWindowOutboxDeliveryPolicy>();
        // Settings per tenant. A database adapter registers its own store, which wins over this one in either order.
        services.TryAddSingleton<IWhatsAppSettingsStore, InMemoryWhatsAppSettingsStore>();
        services.TryAddSingleton<IChannelUnknownSenderCounter, InMemoryChannelUnknownSenderCounter>();
        services.AddSingleton<WhatsAppTenantSettingsService>();
        services.AddSingleton<IWhatsAppSettingsService>(provider => provider.GetRequiredService<WhatsAppTenantSettingsService>());
        services.AddHttpClient(WhatsAppTenantSettingsService.HttpClientName, (provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
            client.BaseAddress = WhatsAppGraphEndpoint.ResolveBaseAddress(
                options, provider.GetRequiredService<IOptions<WhatsAppHostPolicy>>().Value);
            client.Timeout = WhatsAppGraphEndpoint.ResolveTimeout(options);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IChannelConversationResolver>(provider =>
            provider.GetService<IChannelConversationStore>() is { } conversations
                ? new DurableChannelConversationResolver(conversations, provider.GetRequiredService<WhatsAppTenantSettingsService>())
                : new InMemoryChannelConversationResolver(
                    provider.GetRequiredService<IOptions<WhatsAppOptions>>(), provider.GetRequiredService<WhatsAppTenantSettingsService>()));
        services.AddSingleton<IHumanHandoffService, InMemoryHumanHandoffService>();
        services.AddSingleton<IChannelInboundNormalizer, WhatsAppInboundNormalizer>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelOutboundAdapter, WhatsAppChannelOutboundSender>());
        services.TryAddSingleton<IChannelOutboundSender>(provider =>
        {
            var adapters = provider.GetServices<IChannelOutboundAdapter>().ToArray();
            return adapters.Length == 1
                ? adapters[0]
                : new CompositeChannelOutboundSender(adapters);
        });
        // The media downloader and the blob stores depend on the storage usage resolver. A host that registered none
        // (a memory-mode host without media) still composes: this default resolves nothing and says what to register.
        // A host that registers AddLariStorage() before or after this call gets its own resolver.
        services.TryAddSingleton<IStorageUsageResolver, UnconfiguredStorageUsageResolver>();
        services.AddSingleton<WhatsAppMediaDownloader>();

        // A database adapter registers its own spend store, which wins over this one in either order.
        services.TryAddSingleton<IWhatsAppSpendStore, InMemoryWhatsAppSpendStore>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IWhatsAppSpendAlert, WhatsAppSpendAuditAlert>());
        // The rules saved on screen. A database adapter registers its own store, which wins over this one.
        services.TryAddSingleton<IWhatsAppRulesStore, InMemoryWhatsAppRulesStore>();
        services.AddSingleton<WhatsAppRulesSpendSource>();
        services.TryAddSingleton<IWhatsAppSpendSettingsSource>(provider => provider.GetRequiredService<WhatsAppRulesSpendSource>());
        services.AddSingleton<WhatsAppRulesService>();
        services.AddSingleton<IWhatsAppRulesService>(provider => provider.GetRequiredService<WhatsAppRulesService>());
        services.AddSingleton<WhatsAppSpendGuard>();
        services.AddSingleton<WhatsAppStatusProcessor>();
        // Proof of possession is used when the host registers AddLariChannelLinkVerification, in either order.
        services.TryAddSingleton(new ChannelRateLimiter());
        services.TryAddSingleton(new WhatsAppSenderGateOptions
        {
            Audience = Enum.TryParse<WhatsAppAudience>(
                ReadHostConfig(configuration, "Audience", "WHATSAPP_AUDIENCE"), ignoreCase: true, out var audience)
                    ? audience
                    : null
        });
        services.AddSingleton<WhatsAppSenderGate>();
        // Does nothing until the host registers AddLariChannelApprovals and turns it on.
        services.AddSingleton<WhatsAppApprovalBridge>();
        services.TryAddSingleton<RunChannelMarks>();
        services.AddSingleton<WhatsAppInboxWorker>();
        services.AddSingleton<WhatsAppOutboxDispatcher>();
        services.AddHostedService<WhatsAppChannelWorkerService>();

        return services;
    }

    /// <summary>Registers the webhook GET (verify) + POST (receive) endpoints.</summary>
    public static IEndpointRouteBuilder MapWhatsAppWebhooks(
        this IEndpointRouteBuilder endpoints,
        string pathPrefix = "/webhooks/whatsapp")
    {
        return WhatsAppWebhookEndpoints.MapWhatsAppWebhooks(endpoints, pathPrefix);
    }

    private static IServiceCollection AddWhatsAppModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "whatsapp", ModuleCategory.Channels, "WhatsApp")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Mode", "Mode", "off, simulator or meta while no configuration was saved. Empty: meta when a phone number id is set, else off", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("off"), new("simulator"), new("meta")] },
                new ModuleParameterDefinition("GraphApiVersion", "Graph API Version", "Meta Graph API version segment (e.g. v27.0)", IsRequired: false, IsSecret: false, DefaultValue: "v27.0") { Type = ModuleParameterType.Enum, AllowedValues = [new("v23.0"), new("v27.0")], AllowCustomValue = true, ValidationPattern = @"^[vV]?\d{1,3}\.\d{1,2}$", FormatHint = "vMAJOR.MINOR, for example v27.0" },
                new ModuleParameterDefinition("GraphApiBaseUrl", "Graph API Base URL", "Graph API base address; must pass the endpoint policy (https and an allowed host)", IsRequired: false, IsSecret: false, DefaultValue: "https://graph.facebook.com/") { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("RequestTimeoutSeconds", "Request Timeout (s)", "Timeout of one Graph API request, 1 to 300", IsRequired: false, IsSecret: false, DefaultValue: "15") { Type = ModuleParameterType.Int, Min = 1, Max = 300, Unit = "seconds" },
                new ModuleParameterDefinition("VerifyToken", "Webhook Verify Token", "Secret echoed back during webhook verification", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("AppSecret", "App Secret", "Meta app secret for X-Hub-Signature-256 validation", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("AccessToken", "Access Token", "Graph API access token for outbound messages", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("WabaId", "WABA ID", "WhatsApp Business Account ID", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("PhoneNumberId", "Phone Number ID", "Business phone number ID for outbound messages", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("RouterAgentId", "Router Agent ID", "Agent executed for inbound conversations by the worker", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("Audience", "Who Is Answered", "team: only linked numbers, each run as its user; public: anyone who writes. Empty: team when the host verifies sender links. The saved settings of the number win", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("team"), new("public")] },
                new ModuleParameterDefinition("TenantId", "Tenant ID", "Tenant mapped from the configured business phone number", IsRequired: false, IsSecret: false, DefaultValue: "default"),
                new ModuleParameterDefinition("HandoffCommands", "Handoff Commands", "Comma-separated inbound commands that request a human handoff", IsRequired: false, IsSecret: false, DefaultValue: "agente,atendente,falar com humano") { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("MaxOutboxAttempts", "Max Outbox Attempts", "Delivery attempts before a message is dead-lettered", IsRequired: false, IsSecret: false, DefaultValue: "5") { Type = ModuleParameterType.Int, Min = 1 },
                new ModuleParameterDefinition("DebounceWindowSeconds", "Debounce Window (s)", "Per-conversation aggregation window before running the agent", IsRequired: false, IsSecret: false, DefaultValue: "2") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("AgentRunTimeoutSeconds", "Agent Run Timeout (s)", "Wall-clock ceiling for one agent run before a fallback is sent", IsRequired: false, IsSecret: false, DefaultValue: "30") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("UserQuestionsEnabled", "Questions To The Contact", "Lets the agent ask a question with numbered options; the next message of the contact answers", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("MaxInboundPayloadBytes", "Max Inbound Payload Bytes", "Largest accepted webhook body; larger bodies get 413", IsRequired: false, IsSecret: false, DefaultValue: "4194304") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("DefaultTemplateLanguage", "Default Template Language", "Language code for template messages without an explicit one", IsRequired: false, IsSecret: false, DefaultValue: "pt_BR") { Type = ModuleParameterType.Enum, AllowedValues = [new("pt_BR"), new("en_US")], AllowCustomValue = true, ValidationPattern = @"^[a-z]{2,3}(_[A-Z]{2})?$", FormatHint = "language_COUNTRY, for example pt_BR" },
                new ModuleParameterDefinition("MaxMediaSizeBytes", "Max Media Size Bytes", "Largest inbound media file the worker downloads", IsRequired: false, IsSecret: false, DefaultValue: "104857600") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("StoreMode", "Store Mode", "Persistence backend for the inbox/outbox/processed-event stores: 'memory' (process-local, lost on restart) or 'blob' (durable, via the configured storage provider)", IsRequired: false, IsSecret: false, DefaultValue: "memory") { Type = ModuleParameterType.Enum, AllowedValues = [new("memory"), new("blob")] }
            ]
        });

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:whatsapp:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
