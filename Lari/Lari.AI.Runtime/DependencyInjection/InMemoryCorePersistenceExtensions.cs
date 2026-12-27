using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers process-local persistence defaults for the Lari core.</summary>
public static class InMemoryCorePersistenceExtensions
{
    /// <summary>
    /// Registers the in-memory identity, audit, billing, retrieval-catalog, integration,
    /// memory-governance, and module-configuration stores. Existing host registrations are
    /// preserved so this method can be used as a fallback in a composition root.
    /// </summary>
    public static IServiceCollection AddLariInMemoryCorePersistenceStores(this IServiceCollection services)
    {
        services.TryAddSingleton<IUserAccessStore, InMemoryUserAccessStore>();
        services.TryAddSingleton<ISystemSettingsStore, InMemorySystemSettingsStore>();
        services.TryAddSingleton<ITenantStore, InMemoryTenantStore>();
        services.TryAddSingleton<IGlobalSystemSettingsStore, InMemoryGlobalSystemSettingsStore>();
        services.TryAddSingleton<ITenantMembershipStore, InMemoryTenantMembershipStore>();
        services.TryAddSingleton<IAccessProfileStore, InMemoryAccessProfileStore>();
        services.TryAddSingleton<IUserPreferencesStore, InMemoryUserPreferencesStore>();
        services.TryAddSingleton<IAuthenticationSessionStore,InMemoryAuthenticationSessionStore>();
        services.TryAddSingleton<IExternalSignInCodeStore, InMemoryExternalSignInCodeStore>();
        services.TryAddSingleton<ILoginAttemptStore, InMemoryLoginAttemptStore>();
        services.TryAddSingleton<ISecurityAuditStore, InMemorySecurityAuditStore>();
        services.TryAddSingleton<Lari.AI.Core.Tools.Ports.IProblemReportStore, Lari.AI.Runtime.Tools.Infrastructure.InMemory.InMemoryProblemReportStore>();

        services.TryAddSingleton<IBudgetStore, InMemoryBudgetStore>();
        services.TryAddSingleton<IEmbeddingUsageStore, InMemoryEmbeddingUsageStore>();
        services.AddLariInMemoryRagCatalogStore();
        services.TryAddSingleton<IIntegrationCatalogStore, InMemoryIntegrationCatalogStore>();
        services.TryAddSingleton<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore, InMemoryMcpOAuthStore>();

        services.TryAddSingleton<IMemoryPolicyStore, InMemoryMemoryPolicyStore>();
        services.TryAddSingleton<IMemoryAuditStore, InMemoryMemoryAuditStore>();
        services.TryAddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.TryAddSingleton<IModuleConfigStore, InMemoryModuleConfigStore>();
        services.TryAddSingleton<ICapabilityBackendBindingStore, InMemoryCapabilityBackendBindingStore>();

        return services;
    }
}
