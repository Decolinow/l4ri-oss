using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class InMemoryCorePersistenceExtensionsTests
{
    [Fact]
    public void RegistersAllCorePersistenceFallbacks()
    {
        var services = new ServiceCollection();
        services.AddLariInMemoryCorePersistenceStores();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<InMemoryUserAccessStore>(provider.GetRequiredService<IUserAccessStore>());
        Assert.IsType<InMemorySystemSettingsStore>(provider.GetRequiredService<ISystemSettingsStore>());
        Assert.IsType<InMemoryTenantStore>(provider.GetRequiredService<ITenantStore>());
        Assert.IsType<InMemoryGlobalSystemSettingsStore>(provider.GetRequiredService<IGlobalSystemSettingsStore>());
        Assert.IsType<InMemoryTenantMembershipStore>(provider.GetRequiredService<ITenantMembershipStore>());
        Assert.IsType<InMemoryUserPreferencesStore>(provider.GetRequiredService<IUserPreferencesStore>());
        Assert.IsType<InMemoryAuthenticationSessionStore>(provider.GetRequiredService<IAuthenticationSessionStore>());
        Assert.IsType<InMemoryExternalSignInCodeStore>(provider.GetRequiredService<IExternalSignInCodeStore>());
        Assert.IsType<InMemoryLoginAttemptStore>(provider.GetRequiredService<ILoginAttemptStore>());
        Assert.IsType<InMemorySecurityAuditStore>(provider.GetRequiredService<ISecurityAuditStore>());
        Assert.IsType<InMemoryBudgetStore>(provider.GetRequiredService<IBudgetStore>());
        Assert.IsType<InMemoryEmbeddingUsageStore>(provider.GetRequiredService<IEmbeddingUsageStore>());
        Assert.IsType<InMemoryRagCatalogStore>(provider.GetRequiredService<IRagCatalogStore>());
        Assert.IsType<InMemoryIntegrationCatalogStore>(provider.GetRequiredService<IIntegrationCatalogStore>());
        Assert.IsType<InMemoryMemoryPolicyStore>(provider.GetRequiredService<IMemoryPolicyStore>());
        Assert.IsType<InMemoryMemoryAuditStore>(provider.GetRequiredService<IMemoryAuditStore>());
        Assert.IsType<InMemoryModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<InMemoryModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
        Assert.IsType<InMemoryCapabilityBackendBindingStore>(provider.GetRequiredService<ICapabilityBackendBindingStore>());
    }

    [Fact]
    public void PreservesAHostProvidedCoreStore()
    {
        var hostStore = new InMemoryUserAccessStore();
        var services = new ServiceCollection();
        services.AddSingleton<IUserAccessStore>(hostStore);
        services.AddLariInMemoryCorePersistenceStores();

        using var provider = services.BuildServiceProvider();

        Assert.Same(hostStore, provider.GetRequiredService<IUserAccessStore>());
    }
}
