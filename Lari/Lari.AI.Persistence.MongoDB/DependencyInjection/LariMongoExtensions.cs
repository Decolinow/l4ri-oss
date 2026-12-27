using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Persistence.MongoDB.Scheduling;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Persistence.MongoDB.Auditing;
using Lari.AI.Persistence.MongoDB.BackgroundActions;
using Lari.AI.Persistence.MongoDB.Agents;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.MongoDB.Memory;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Persistence.MongoDB.Modules;
using Lari.AI.Persistence.MongoDB.Placeholders;
using Lari.AI.Persistence.MongoDB.Prompts;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Secrets;
using Lari.AI.Persistence.MongoDB.Serialization;
using Lari.AI.Persistence.MongoDB.Skills;
using Lari.AI.Persistence.MongoDB.UserMedia;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Persistence.MongoDB.Statistics;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.DependencyInjection;

/// <summary>Service registration for the MongoDB persistence adapters.</summary>
public static class LariMongoExtensions
{
    /// <summary>
    /// Registers the MongoDB stores of personal access tokens (<c>personal_access_tokens</c>) and outbound webhooks
    /// (<c>webhook_subscriptions</c>, <c>webhook_deliveries</c>) with their index migrations. They win over the in-memory
    /// defaults of <c>AddLariPersonalAccessTokens</c> and <c>AddLariWebhooks</c> in either call order.
    /// </summary>
    public static IServiceCollection AddLariMongoTokenAndWebhookStores(this IServiceCollection services)
    {
        services.AddMongoStore<Lari.AI.Core.Identity.PersonalTokens.IPersonalAccessTokenStore, Lari.AI.Persistence.MongoDB.Identity.MongoPersonalAccessTokenStore>();
        services.AddMongoStore<Lari.AI.Core.Webhooks.IWebhookStore, Lari.AI.Persistence.MongoDB.Webhooks.MongoWebhookStore>();
        return services;
    }

    /// <summary>
    /// Registers the MongoDB stores of the home: connection, granted entities, limits and audit, with their index migrations.
    /// </summary>
    public static IServiceCollection AddLariMongoHomeStores(this IServiceCollection services)
    {
        services.AddSingleton<Lari.AI.Core.Home.Ports.IHomeConnectionStore, Lari.AI.Persistence.MongoDB.Home.MongoHomeConnectionStore>();
        services.AddMongoStore<Lari.AI.Core.Home.Ports.IHomeEntityGrantStore, Lari.AI.Persistence.MongoDB.Home.MongoHomeEntityGrantStore>();
        services.AddSingleton<Lari.AI.Core.Home.Ports.IHomeLimitsStore, Lari.AI.Persistence.MongoDB.Home.MongoHomeLimitsStore>();
        services.AddMongoStore<Lari.AI.Core.Home.Ports.IHomeAuditStore, Lari.AI.Persistence.MongoDB.Home.MongoHomeAuditStore>();
        services.AddSingleton<Lari.AI.Core.Home.Ports.IHomeAuditSink>(
            provider => provider.GetRequiredService<Lari.AI.Core.Home.Ports.IHomeAuditStore>());
        return services;
    }

    /// <summary>Registers the optional Mongo-backed security audit store and migration.</summary>
    public static IServiceCollection AddLariMongoSecurityAuditStore(this IServiceCollection services)
        => services.AddMongoStore<ISecurityAuditStore, MongoSecurityAuditStore>();

    /// <summary>
    /// Registers the optional Mongo-backed <see cref="IStoragePreferenceStore"/> (collection
    /// <c>storage_preferences</c>) and its migration. It wins over the in-memory fallback that
    /// <c>AddLariStorage()</c> registers with <c>TryAddSingleton</c>, in either call order; a host's own store
    /// registered with <c>AddSingleton</c> after this call replaces it (the last registration is resolved).
    /// </summary>
    public static IServiceCollection AddLariMongoStoragePreferenceStore(this IServiceCollection services)
        => services.AddMongoStore<IStoragePreferenceStore, MongoStoragePreferenceStore>();

    /// <summary>
    /// Registers the optional Mongo-backed <see cref="IUserMediaRecordStore"/> (collections <c>user_media</c> and
    /// <c>user_media_leases</c>) and its migration. It wins over the in-memory index that <c>AddLariStorage()</c> registers with
    /// <c>TryAddSingleton</c>, in either call order, so the expiry dates and the sweeper lease are shared by every replica.
    /// </summary>
    public static IServiceCollection AddLariMongoUserMediaRecordStore(this IServiceCollection services)
        => services.AddMongoStore<IUserMediaRecordStore, MongoUserMediaRecordStore>();

    /// <summary>
    /// Registers the durable <see cref="ILoginAttemptStore"/> (collection <c>login_attempts</c>, TTL index) so failed-login
    /// counters and lockouts survive a restart. It wins over the in-memory default of
    /// <c>AddLariInMemoryCorePersistenceStores()</c> in either call order.
    /// </summary>
    public static IServiceCollection AddLariMongoLoginAttemptStore(this IServiceCollection services)
        => services.AddMongoStore<ILoginAttemptStore, MongoLoginAttemptStore>();

    /// <summary>
    /// Registers the durable <see cref="IScheduledTriggerRunStore"/> (collection <c>scheduled_trigger_runs</c>, unique-key claim and
    /// TTL index) so that replicas run each scheduled trigger once per interval and a restart does not reset the clock. It wins over
    /// the in-memory default of <c>AddScheduledTriggerDispatcher()</c> in either call order.
    /// </summary>
    public static IServiceCollection AddLariMongoScheduledTriggerRunStore(this IServiceCollection services)
        => services.AddMongoStore<IScheduledTriggerRunStore, MongoScheduledTriggerRunStore>();

    /// <summary>Registers the Mongo-backed module enablement store and migration.</summary>
    public static IServiceCollection AddLariMongoModuleEnablementStore(this IServiceCollection services)
        => services.AddMongoStore<IModuleEnablementStore, MongoModuleEnablementStore>();

    /// <summary>
    /// Registers the optional durable host-global embedding-pricing store.
    /// Pass configuration-bound rows to seed an initially empty catalog. On
    /// later starts, persisted administrator changes take precedence over the
    /// same seed values.
    /// </summary>
    public static IServiceCollection AddLariMongoEmbeddingPricingOverrideStore(
        this IServiceCollection services,
        IEnumerable<EmbeddingPricingOverride>? initialOverrides = null)
    {
        foreach (var pricingOverride in initialOverrides ?? [])
        {
            services.AddSingleton(pricingOverride);
        }

        return services.AddMongoStore<IEmbeddingPricingOverrideStore, MongoEmbeddingPricingOverrideStore>();
    }

    /// <summary>
    /// Registers the MongoDB budget hold store (<c>budget_holds</c>, one document per tenant): the atomic check-and-hold that makes a token or
    /// currency budget exact across the replicas of a host. <c>AddLariMongoPersistence</c> registers it; the host selects it with its hold mode.
    /// </summary>
    public static IServiceCollection AddLariMongoBudgetReservationStore(this IServiceCollection services)
        => services.AddMongoStore<IBudgetReservationStore, MongoBudgetReservationStore>();

    /// <summary>
    /// Registers the MongoDB chat input quota store (<c>chat_input_usage</c>): the atomic counters of the saved long chat messages that make the
    /// per-session and per-user caps hold across the replicas of a host. <c>AddLariMongoPersistence</c> registers it; the host selects it with
    /// <c>Lari:Chat:QuotaStore</c>.
    /// </summary>
    public static IServiceCollection AddLariMongoLargeInputQuotaStore(this IServiceCollection services)
        => services.AddMongoStore<ILargeInputQuotaStore, MongoLargeInputQuotaStore>();

    /// <summary>Registers the whole MongoDB persistence with no custom CA; same as the overload with a <c>tlsCaFile</c> of <see langword="null"/>.</summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="connectionString">The MongoDB connection string.</param>
    /// <param name="databaseName">The database the stores use.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddLariMongoPersistence(this IServiceCollection services, string connectionString, string databaseName)
        => services.AddLariMongoPersistence(connectionString, databaseName, tlsCaFile: null);

    /// <summary>
    /// Same as the overload without a CA, with an optional PEM file of the CA that signed the MongoDB server certificate
    /// (see <see cref="MongoTlsSettings"/>); TLS is then required and only that CA is trusted.
    /// </summary>
    public static IServiceCollection AddLariMongoPersistence(
        this IServiceCollection services, string connectionString, string databaseName, string? tlsCaFile)
    {
        // Fail at startup, not at the first query, when the CA file is wrong.
        var clientSettings = MongoTlsSettings.CreateClientSettings(connectionString, tlsCaFile);
        LariMongoSerialization.Configure();
        // Store latency and errors through the driver's command events (lari.store.duration, lari.store.errors).
        MongoCommandMetricsSubscriber.Install(clientSettings);

        services.AddSingleton<IMongoClient>(_ => new MongoClient(clientSettings));
        services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(databaseName));
        // The MongoDB card of the Storage and health view.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStorageStatisticsSource, MongoStorageStatisticsSource>());

        services.AddMongoStore<IChatMessageStore, MongoChatStore>();
        services.AddMongoStore<IChatSessionStore, MongoChatSessionStore>();
        services.AddMongoStore<IAgentRegistry, MongoAgentRegistry>();
        services.AddMongoStore<IAgentOverrideStore, MongoAgentOverrideStore>();
        services.AddMongoStore<ICliApprovalStore, MongoCliApprovalStore>();
        services.AddMongoStore<ICliSessionStore, MongoCliSessionStore>();
        services.AddMongoStore<IRunStore, MongoRunStore>();
        services.AddMongoStore<IAgentRunEventStore, MongoAgentRunEventStore>();
        services.AddMongoStore<IRunCheckpointStore, MongoRunCheckpointStore>();
        services.AddMongoStore<IRunStepIdempotencyStore, MongoRunStepIdempotencyStore>();
        services.AddMongoStore<IRunArtifactStore, MongoRunArtifactStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelApprovals.IChannelApprovalPromptStore, Lari.AI.Persistence.MongoDB.ChannelApprovals.MongoChannelApprovalPromptStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelApprovals.IChannelSenderLinkStore, Lari.AI.Persistence.MongoDB.ChannelApprovals.MongoChannelSenderLinkStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelSettings.IWhatsAppSettingsStore, Lari.AI.Persistence.MongoDB.ChannelSettings.MongoWhatsAppSettingsStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelSettings.IWhatsAppSpendStore, Lari.AI.Persistence.MongoDB.ChannelSettings.MongoWhatsAppSpendStore>();
        services.AddSingleton<Lari.AI.Core.ChannelSettings.IWhatsAppRulesStore, Lari.AI.Persistence.MongoDB.ChannelSettings.MongoWhatsAppRulesStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelSettings.IChannelConversationStore, Lari.AI.Persistence.MongoDB.ChannelSettings.MongoChannelConversationStore>();
        services.AddMongoStore<Lari.AI.Core.ChannelSettings.IChannelUnknownSenderCounter, Lari.AI.Persistence.MongoDB.ChannelSettings.MongoChannelUnknownSenderCounter>();
        services.AddLariMongoHomeStores();
        services.AddMongoStore<IBackgroundActionStore, MongoBackgroundActionStore>();
        services.AddMongoStore<Lari.AI.Core.Tools.Ports.IProblemReportStore, Lari.AI.Persistence.MongoDB.Tools.MongoProblemReportStore>();
        services.AddLariMongoVoiceStores();
        services.AddLariMongoBudgetReservationStore();
        services.AddLariMongoLargeInputQuotaStore();
        services.AddMongoStore<IUserAccessStore, MongoUserAccessStore>();
        services.AddMongoStore<IAuthenticationSessionStore, MongoAuthenticationSessionStore>();
        services.AddMongoStore<ISystemSettingsStore, MongoSystemSettingsStore>();
        services.AddMongoStore<ITenantStore, MongoTenantStore>();
        services.AddSingleton<IGlobalSystemSettingsStore, MongoGlobalSystemSettingsStore>();
        services.AddMongoStore<ITenantMembershipStore, MongoTenantMembershipStore>();
        services.AddSingleton<ILegacyAccessDataProbe>(provider => new MongoLegacyAccessDataProbe(provider.GetRequiredService<IMongoDatabase>()));
        services.AddMongoStore<IAccessProfileStore, MongoAccessProfileStore>();
        services.AddMongoStore<IUserPreferencesStore, MongoUserPreferencesStore>();
        services.AddMongoStore<IExternalSignInCodeStore, MongoExternalSignInCodeStore>();
        services.AddMongoStore<Lari.AI.Core.Identity.OAuthServer.IOAuthServerStore, Lari.AI.Persistence.MongoDB.Identity.MongoOAuthServerStore>();
        services.AddMongoStore<Lari.AI.Core.Voice.Links.IVoiceLinkStore, Lari.AI.Persistence.MongoDB.Identity.MongoVoiceLinkStore>();
        services.AddMongoStore<ISecretStore, MongoSecretStore>();
        services.AddMongoStore<IBudgetStore, MongoBudgetStore>();
        services.AddMongoStore<IEmbeddingUsageStore, MongoEmbeddingUsageStore>();
        services.AddMongoStore<IGenerationUsageStore, MongoGenerationUsageStore>();
        services.AddMongoStore<IGenerationJobLedger, MongoGenerationJobLedger>();
        services.AddMongoStore<IUsageRollupStore, MongoUsageRollupStore>();
        services.AddMongoStore<IUsageExportStateStore, MongoUsageExportStateStore>();
        services.AddMongoStore<IPlaceholderRegistry, MongoPlaceholderRegistry>();
        services.AddMongoStore<IPromptCatalog, MongoPromptCatalog>();
        services.AddMongoStore<ISkillCatalog, MongoSkillCatalog>();
        services.AddMongoStore<IModuleConfigStore, MongoModuleConfigStore>();
        services.AddMongoStore<ICapabilityBackendBindingStore, MongoCapabilityBackendBindingStore>();
        services.AddSingleton<IModuleCollectionProvisioner, MongoModuleCollectionProvisioner>();
        services.AddMongoStore<IMemoryBackend, MongoFullTextMemoryBackend>();
        services.AddHostedService<MongoIndexMigrationService>();
        // Declared purely for admin-UI visibility (Parameters previously
        // empty here meant the "Configure" panel showed "no configurable
        // parameters" even though this module obviously has some) —
        // IsReadOnly: true because this connection is established once at
        // host startup from ConnectionStrings:Mongo and shared globally across every tenant. There is no
        // tenant-specific MongoDB connection to resolve to, so editing must
        // be refused unconditionally, not left to accidentally "work" via
        // IModuleConfigStore while never actually being read by anything.
        services.AddSingleton(new ModuleDescriptor(
            "mongodb", ModuleCategory.Persistence, "MongoDB")
        {
            // C1:
            // the framework cannot run without a core storage backend, and this is one.
            IsCore = true,
            HostConfigurationKey = "ConnectionStrings:Mongo",
            Parameters =
            [
                new ModuleParameterDefinition(
                    "ConnectionString", "Connection String",
                    "MongoDB connection string this host was started with.",
                    IsRequired: true, IsSecret: true, DefaultValue: null)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "Database", "Database Name",
                    "MongoDB database name this host was started with.",
                    IsRequired: true, IsSecret: false, DefaultValue: databaseName)
                { IsReadOnly = true }
            ]
        });

        return services;
    }
}
