using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Agents;
using Lari.AI.Persistence.PostgreSql.BackgroundActions;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Catalogs;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Identity;
using Lari.AI.Persistence.PostgreSql.Integrations;
using Lari.AI.Persistence.PostgreSql.Memory;
using Lari.AI.Persistence.PostgreSql.Modules;
using Lari.AI.Persistence.PostgreSql.Retrieval;
using Lari.AI.Persistence.PostgreSql.Runs;
using Lari.AI.Persistence.PostgreSql.Statistics;
using Lari.AI.Persistence.PostgreSql.UserMedia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.DependencyInjection;

/// <summary>
/// DI registration extensions for the PostgreSQL storage adapter: the core store set (<see cref="AddLariPostgresPersistence"/>), the
/// opt-in memory policy, storage preference, RAG policy and login attempt stores, and the separate RAG catalog, integration catalog and
/// memory governance registrations. Every store shares the <see cref="NpgsqlDataSource"/> registered by <see cref="AddLariPostgresPersistence"/>.
/// </summary>
public static class LariPostgresExtensions
{
    /// <summary>
    /// Registers the PostgreSQL core-storage adapter: the same core contract set as <c>Lari.AI.Persistence.MongoDB</c>
    /// (agents, runs, conversations, identity and authentication, settings, secrets, catalogs, module stores, billing and usage
    /// ledgers, full-text memory, CLI approvals and sessions). The RAG catalog and its cleanup tasks, the managed integration catalog,
    /// memory governance and the failed-login counters are separate registrations (<see cref="AddLariPostgresRagCatalogStore"/>,
    /// <see cref="AddLariPostgresIntegrationCatalogStore"/>, <see cref="AddLariPostgresMemoryGovernanceStores"/>,
    /// <see cref="AddLariPostgresLoginAttemptStore"/>); the memory policy-template, ranking-policy, RAG policy and storage preference stores are opt-in through <see cref="AddLariPostgresMemoryPolicyStores"/>, <see cref="AddLariPostgresRagPolicyStore"/> and <see cref="AddLariPostgresStoragePreferenceStore"/>. <see cref="NpgsqlDataSource"/> is registered with <c>TryAddSingleton</c>, so calling
    /// this alongside another Postgres-backed package shares one connection pool.
    /// </summary>
    public static IServiceCollection AddLariPostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        // The data source carries the store latency and error metrics (lari.store.duration, lari.store.errors).
        services.TryAddSingleton(_ => Lari.AI.Persistence.PostgreSql.Shared.PostgresCommandMetrics.CreateDataSource(connectionString));
        // The PostgreSQL card of the Storage and health view.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStorageStatisticsSource, PostgresStorageStatisticsSource>());

        services.AddSingleton<IChatSessionStore, PostgresChatSessionStore>();
        services.AddSingleton<ISystemSettingsStore, PostgresSystemSettingsStore>();
        services.AddSingleton<IUserAccessStore, PostgresUserAccessStore>();
        services.AddSingleton<ITenantStore, PostgresTenantStore>();
        services.AddSingleton<IGlobalSystemSettingsStore, PostgresGlobalSystemSettingsStore>();
        services.AddSingleton<ITenantMembershipStore, PostgresTenantMembershipStore>();
        services.AddSingleton<ILegacyAccessDataProbe>(provider => new PostgresLegacyAccessDataProbe(provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<IAccessProfileStore, PostgresAccessProfileStore>();
        services.AddSingleton<IUserPreferencesStore, PostgresUserPreferencesStore>();
        services.AddSingleton<IModuleEnablementStore, PostgresModuleEnablementStore>();
        services.AddSingleton<IModuleConfigStore, PostgresModuleConfigStore>();
        services.AddSingleton<ICliApprovalStore, PostgresCliApprovalStore>();
        services.AddSingleton<ICliSessionStore, PostgresCliSessionStore>();
        services.AddSingleton<IBudgetStore, PostgresBudgetStore>();
        services.AddSingleton<IMemoryBackend, PostgresFullTextMemoryBackend>();
        services.AddSingleton<IAgentRegistry, PostgresAgentRegistry>();
        services.AddSingleton<IAgentOverrideStore, PostgresAgentOverrideStore>();
        services.AddSingleton<IRunStore, PostgresRunStore>();
        services.AddSingleton<IChatMessageStore, PostgresChatMessageStore>();
        services.AddSingleton<IExternalSignInCodeStore, PostgresExternalSignInCodeStore>();
        services.AddSingleton<Lari.AI.Core.Identity.OAuthServer.IOAuthServerStore, Lari.AI.Persistence.PostgreSql.Identity.PostgresOAuthServerStore>();
        services.AddSingleton<Lari.AI.Core.Voice.Links.IVoiceLinkStore, Lari.AI.Persistence.PostgreSql.Identity.PostgresVoiceLinkStore>();
        services.AddSingleton<IAuthenticationSessionStore, PostgresAuthenticationSessionStore>();
        services.AddSingleton<IEmbeddingUsageStore, PostgresEmbeddingUsageStore>();
        services.AddSingleton<IGenerationUsageStore, PostgresGenerationUsageStore>();
        services.AddSingleton<IGenerationJobLedger, PostgresGenerationJobLedger>();
        services.AddSingleton<IUsageRollupStore, PostgresUsageRollupStore>();
        services.AddSingleton<IUsageExportStateStore, PostgresUsageExportStateStore>();
        services.AddSingleton<IEmbeddingPricingOverrideStore>(sp => new PostgresEmbeddingPricingOverrideStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<ISecurityAuditStore, PostgresSecurityAuditStore>();
        services.AddSingleton<ISecretStore, PostgresSecretStore>();
        services.AddSingleton<ICapabilityBackendBindingStore, PostgresCapabilityBackendBindingStore>();
        services.AddSingleton<IPromptCatalog, PostgresPromptCatalog>();
        services.AddSingleton<ISkillCatalog, PostgresSkillCatalog>();
        services.AddSingleton<IPlaceholderRegistry, PostgresPlaceholderRegistry>();
        services.AddSingleton<IRunCheckpointStore, PostgresRunCheckpointStore>();
        services.AddSingleton<IRunStepIdempotencyStore, PostgresRunStepIdempotencyStore>();
        services.AddSingleton<IRunArtifactStore, PostgresRunArtifactStore>();
        services.AddSingleton<IBackgroundActionStore, PostgresBackgroundActionStore>();
        services.AddLariPostgresBudgetReservationStore();
        services.AddLariPostgresLargeInputQuotaStore();
        services.AddSingleton<IAgentRunEventStore, PostgresAgentRunEventStore>();
        services.AddSingleton(new ModuleDescriptor(
            "postgresql", ModuleCategory.Persistence, "PostgreSQL")
        {
            // C1:
            // same reasoning as "mongodb" — a core storage backend, not an optional add-on.
            IsCore = true,
            HostConfigurationKey = "ConnectionStrings:Postgres",
            Parameters =
            [
                // Same reasoning as the MongoDB connection: established once at host startup from ConnectionStrings:Postgres and
                // shared by every tenant, so it is shown (masked) and never editable.
                new ModuleParameterDefinition(
                    "ConnectionString", "Connection String",
                    "PostgreSQL connection string this host was started with.",
                    IsRequired: true, IsSecret: true, DefaultValue: null)
                { IsReadOnly = true }
            ]
        });

        return services;
    }

    /// <summary>
    /// Registers the PostgreSQL budget hold store (<c>lari_budget_holds</c>): the atomic check-and-hold (a transaction under a tenant advisory
    /// lock) that makes a token or currency budget exact across the replicas of a host. <c>AddLariPostgresPersistence</c> registers it.
    /// </summary>
    public static IServiceCollection AddLariPostgresBudgetReservationStore(this IServiceCollection services)
        => services.AddSingleton<IBudgetReservationStore, PostgresBudgetReservationStore>();

    /// <summary>
    /// Registers the PostgreSQL chat input quota store (<c>lari_chat_input_usage</c>): the atomic counters of the saved long chat messages
    /// (a transaction under a per-user advisory lock) that make the per-session and per-user caps hold across the replicas of a host.
    /// <c>AddLariPostgresPersistence</c> registers it; the host selects it with <c>Lari:Chat:QuotaStore</c>.
    /// </summary>
    public static IServiceCollection AddLariPostgresLargeInputQuotaStore(this IServiceCollection services)
        => services.AddSingleton<ILargeInputQuotaStore, PostgresLargeInputQuotaStore>();

    /// <summary>
    /// Opt-in: registers <see cref="IMemoryPolicyTemplateStore"/> (table <c>lari_memory_policy_templates</c>) and
    /// <see cref="IMemoryRankingPolicyStore"/> (table <c>lari_memory_ranking_policies</c>) backed by PostgreSQL. Requires
    /// <see cref="NpgsqlDataSource"/> (registered by <see cref="AddLariPostgresPersistence"/>). The durable stores win
    /// over the in-memory defaults of <c>AddLariInMemoryMemoryDefaults()</c> in either call order. Tables are created on
    /// first use.
    /// </summary>
    public static IServiceCollection AddLariPostgresMemoryPolicyStores(this IServiceCollection services)
    {
        services.AddSingleton<IMemoryPolicyTemplateStore, PostgresMemoryPolicyTemplateStore>();
        services.AddSingleton<IMemoryRankingPolicyStore, PostgresMemoryRankingPolicyStore>();
        return services;
    }

    /// <summary>
    /// Opt-in: registers <see cref="IStoragePreferenceStore"/> (table <c>lari_storage_preferences</c>) backed by
    /// PostgreSQL. Requires <see cref="NpgsqlDataSource"/> (registered by <see cref="AddLariPostgresPersistence"/>). It
    /// wins over the in-memory fallback that <c>AddLariStorage()</c> registers with <c>TryAddSingleton</c>, in either call
    /// order; a host's own store registered with <c>AddSingleton</c> after this call replaces it. The table is created on
    /// first use.
    /// </summary>
    public static IServiceCollection AddLariPostgresStoragePreferenceStore(this IServiceCollection services)
    {
        services.AddSingleton<IStoragePreferenceStore, PostgresStoragePreferenceStore>();
        return services;
    }

    /// <summary>
    /// Opt-in: registers <see cref="IUserMediaRecordStore"/> (tables <c>lari_user_media</c> and <c>lari_user_media_leases</c>) backed by
    /// PostgreSQL, so a replicated PostgreSQL host keeps the per-user media index in the database. Requires
    /// <see cref="NpgsqlDataSource"/> (registered by <see cref="AddLariPostgresPersistence"/>). It wins over the in-memory fallback
    /// that <c>AddLariStorage()</c> registers with <c>TryAddSingleton</c>, in either call order. The tables are created on first use.
    /// </summary>
    public static IServiceCollection AddLariPostgresUserMediaRecordStore(this IServiceCollection services)
    {
        services.AddSingleton<IUserMediaRecordStore, PostgresUserMediaRecordStore>();
        return services;
    }

    /// <summary>
    /// Opt-in: registers <see cref="IRagPolicyStore"/> (table <c>lari_rag_policies</c>) backed by PostgreSQL. Requires
    /// <see cref="NpgsqlDataSource"/> (registered by <see cref="AddLariPostgresPersistence"/>). It wins over the
    /// in-memory default of <c>AddLariInMemoryMemoryDefaults()</c> in either call order. The table is created on first
    /// use.
    /// </summary>
    public static IServiceCollection AddLariPostgresRagPolicyStore(this IServiceCollection services)
    {
        services.AddSingleton<IRagPolicyStore, PostgresRagPolicyStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IRagCatalogStore"/> (tables <c>lari_rag_collections</c> and <c>lari_rag_documents</c>, also as the
    /// concrete <see cref="PostgresRagCatalogStore"/> the module gate wraps) and <see cref="IRagCleanupStore"/> (table
    /// <c>lari_rag_cleanup_tasks</c>) and <see cref="IRagSourceSettingsStore"/> (tables <c>lari_rag_source_settings</c> and
    /// <c>lari_rag_reference_only_documents</c>) backed by PostgreSQL. Requires <see cref="NpgsqlDataSource"/> (registered by
    /// <see cref="AddLariPostgresPersistence"/>). The tables are created on first use.
    /// </summary>
    public static IServiceCollection AddLariPostgresRagCatalogStore(this IServiceCollection services)
    {
        services.AddSingleton<PostgresRagCatalogStore>();
        services.RemoveAll<IRagCatalogStore>();
        services.AddSingleton<IRagCatalogStore>(provider => provider.GetRequiredService<PostgresRagCatalogStore>());
        services.RemoveAll<IRagCleanupStore>();
        services.AddSingleton<IRagCleanupStore, PostgresRagCleanupStore>();
        services.RemoveAll<IRagSourceSettingsStore>();
        services.AddSingleton<IRagSourceSettingsStore, PostgresRagSourceSettingsStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IIntegrationCatalogStore"/> (managed API tools and MCP servers; tables <c>lari_api_tools</c>,
    /// <c>lari_mcp_servers</c> and <c>lari_mcp_server_tools</c>) backed by PostgreSQL. Requires <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddLariPostgresIntegrationCatalogStore(this IServiceCollection services)
    {
        services.RemoveAll<IIntegrationCatalogStore>();
        services.AddSingleton<IIntegrationCatalogStore, PostgresIntegrationCatalogStore>();
        // The OAuth connections and pending attempts of remote MCP servers (tables lari_mcp_oauth_connections and
        // lari_mcp_oauth_attempts); no token is stored there.
        services.RemoveAll<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore>();
        services.AddSingleton<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore, PostgresMcpOAuthStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IMemoryPolicyStore"/> (table <c>lari_memory_governance_policies</c>) and
    /// <see cref="IMemoryAuditStore"/> (table <c>lari_memory_audit_log</c>), the memory graph and vector job stores and the embedding state store
    /// (tables <c>lari_memory_graph_jobs</c>, <c>lari_memory_vector_jobs</c>, <c>lari_memory_embedding_states</c>) backed by PostgreSQL. Requires
    /// <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddLariPostgresMemoryGovernanceStores(this IServiceCollection services)
    {
        services.RemoveAll<IMemoryPolicyStore>();
        services.AddSingleton<IMemoryPolicyStore, PostgresMemoryPolicyStore>();
        services.RemoveAll<IMemoryAuditStore>();
        services.AddSingleton<IMemoryAuditStore, PostgresMemoryAuditStore>();
        services.RemoveAll<Lari.AI.Core.Memory.Graph.IMemoryGraphJobStore>();
        services.AddSingleton<Lari.AI.Core.Memory.Graph.IMemoryGraphJobStore, PostgresMemoryGraphJobStore>();
        services.RemoveAll<Lari.AI.Core.Memory.Vector.IMemoryVectorJobStore>();
        services.AddSingleton<Lari.AI.Core.Memory.Vector.IMemoryVectorJobStore, PostgresMemoryVectorJobStore>();
        services.RemoveAll<Lari.AI.Core.Memory.Vector.IMemoryEmbeddingStateStore>();
        services.AddSingleton<Lari.AI.Core.Memory.Vector.IMemoryEmbeddingStateStore, PostgresMemoryEmbeddingStateStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="ILoginAttemptStore"/> (table <c>lari_login_attempts</c>) backed by PostgreSQL, so a lockout
    /// survives a restart and is shared by replicas. Requires <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddLariPostgresLoginAttemptStore(this IServiceCollection services)
    {
        services.RemoveAll<ILoginAttemptStore>();
        services.AddSingleton<ILoginAttemptStore>(provider =>
            new PostgresLoginAttemptStore(provider.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }

    /// <summary>
    /// Registers <see cref="Lari.AI.Core.Scheduling.Ports.IScheduledTriggerRunStore"/> (table <c>lari_scheduled_trigger_runs</c>) backed by
    /// PostgreSQL, so every replica shares the last run of each trigger and the interval holds across replicas and restarts. Requires
    /// <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddLariPostgresScheduledTriggerRunStore(this IServiceCollection services)
    {
        services.RemoveAll<Lari.AI.Core.Scheduling.Ports.IScheduledTriggerRunStore>();
        services.AddSingleton<Lari.AI.Core.Scheduling.Ports.IScheduledTriggerRunStore>(provider =>
            new Lari.AI.Persistence.PostgreSql.Scheduling.PostgresScheduledTriggerRunStore(provider.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }

    /// <summary>
    /// Registers <see cref="Lari.AI.Core.Identity.PersonalTokens.IPersonalAccessTokenStore"/> (table <c>lari_personal_access_tokens</c>) and
    /// <see cref="Lari.AI.Core.Webhooks.IWebhookStore"/> (tables <c>lari_webhook_subscriptions</c> and <c>lari_webhook_deliveries</c>) backed by
    /// PostgreSQL, so tokens, subscriptions and the delivery log survive a restart and are shared by replicas. Each replaces an earlier
    /// registration of its port. Requires <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddLariPostgresTokenAndWebhookStores(this IServiceCollection services)
    {
        services.RemoveAll<Lari.AI.Core.Identity.PersonalTokens.IPersonalAccessTokenStore>();
        services.AddSingleton<Lari.AI.Core.Identity.PersonalTokens.IPersonalAccessTokenStore>(provider =>
            new Lari.AI.Persistence.PostgreSql.Identity.PostgresPersonalAccessTokenStore(provider.GetRequiredService<NpgsqlDataSource>()));
        services.RemoveAll<Lari.AI.Core.Webhooks.IWebhookStore>();
        services.AddSingleton<Lari.AI.Core.Webhooks.IWebhookStore>(provider =>
            new Lari.AI.Persistence.PostgreSql.Webhooks.PostgresWebhookStore(provider.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }
}
