using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.Logging;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the default billing and usage services shared by LARI hosts.
/// Store implementations remain the responsibility of each host.
/// </summary>
public static class CoreBillingServiceExtensions
{
    /// <summary>
    /// Adds default core billing services while preserving host-provided stores
    /// and service overrides. The configured embedding pricing rows seed only
    /// the in-memory fallback store.
    /// </summary>
    public static IServiceCollection AddLariCoreBillingServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var billingOptions = BillingOptions.FromConfiguration(configuration);
        Lari.AI.Core.Billing.Domain.TokenBudgetWeights.Configure(billingOptions.CacheReadTokenWeight);
        services.TryAddSingleton(billingOptions);
        services.TryAddSingleton(LocalGpuCostOptions.FromConfiguration(configuration));
        services.AddLariCorePricingServices();
        services.TryAddSingleton<IEmbeddingPricingOverrideStore>(_ =>
            new InMemoryEmbeddingPricingOverrideStore(
                EmbeddingPricingBinder.BindOverrides(configuration)));
        services.TryAddSingleton<IEmbeddingPricingService>(provider =>
            new PersistedEmbeddingPricingService(
                new DefaultEmbeddingPricingService(livePricing: provider.GetService<IPricingService>()),
                provider.GetRequiredService<IEmbeddingPricingOverrideStore>(),
                provider.GetService<IPricingCatalog>()));
        services.TryAddSingleton(GenerationJobOptions.FromConfiguration(configuration));
        services.AddGenerationCostTracking();
        // The holds of calls in flight: one process by default; a host with a durable provider selects the shared store (AddLariApiBudgetHolds).
        services.TryAddSingleton(BudgetHoldOptions.FromConfiguration(configuration));
        services.TryAddSingleton<IBudgetReservationStore>(provider =>
            new InMemoryBudgetReservationStore(provider.GetService<TimeProvider>(), provider.GetRequiredService<BudgetHoldOptions>().MaxPerTenant));
        services.TryAddSingleton<IBudgetHoldMetrics, LariBudgetHoldMetrics>();
        services.TryAddSingleton<IBudgetService, BudgetService>();
        // The size of the next call of an agent, computed from its definition (no shared state): the budget progress screen and the hold agree.
        services.TryAddSingleton(PreflightOptions.FromConfiguration(configuration));
        services.TryAddSingleton<IPreflightEstimator>(provider => new AgentPreflightEstimator(
            provider.GetService<RuntimeContextOptions>(),
            provider.GetRequiredService<PreflightOptions>(),
            provider.GetService<IPricingService>(),
            provider.GetService<Lari.AI.Core.Providers.Ports.IChatClientProvider>()));
        services.TryAddSingleton<IBudgetProgressService, BudgetProgressService>();
        services.TryAddSingleton(UsageLedgerOptions.FromConfiguration(configuration));
        services.TryAddSingleton(provider =>
        {
            var options = provider.GetRequiredService<UsageLedgerOptions>();
            var root = AgentWorkspaceRoot.Resolve(configuration);
            var path = options.OutboxPath is null
                ? Path.Combine(root, ".lari-system", "ledger-outbox")
                : Path.IsPathRooted(options.OutboxPath) ? options.OutboxPath : Path.Combine(root, options.OutboxPath);
            return new UsageLedgerOutbox(path, options.OutboxMaxMegabytes * 1024L * 1024L);
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, UsageLedgerOutboxReplayService>());
        services.TryAddSingleton<IUsageLedgerWriter>(provider =>
            new UsageLedgerWriter(
                provider.GetService<IEmbeddingUsageStore>(),
                provider.GetRequiredService<UsageLedgerOptions>(),
                provider.GetService<UsageLedgerOutbox>(),
                provider.GetService<ILogger<UsageLedgerWriter>>(),
                provider.GetService<Lari.AI.Core.Agents.Ports.IAgentRegistry>(),
                provider.GetService<IUsageRollupStore>(),
                provider.GetService<TimeProvider>()));
        services.TryAddSingleton<IEmbeddingUsageTracker>(provider =>
            new DefaultEmbeddingUsageTracker(
                provider.GetService<IUsageLedgerWriter>(),
                provider.GetService<IBudgetService>(),
                provider.GetService<IEmbeddingPricingService>(),
                provider.GetService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetry>()));
        services.TryAddSingleton<IModelCallUsageRecorder>(provider =>
            new DefaultModelCallUsageRecorder(
                provider.GetService<IUsageLedgerWriter>(),
                provider.GetService<IPricingService>(),
                provider.GetService<ICostCalculator>(),
                provider.GetService<ILogger<DefaultModelCallUsageRecorder>>(),
                provider.GetService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetry>(),
                provider.GetService<IBudgetService>(),
                provider.GetService<BillingOptions>()));
        services.TryAddSingleton(UsageAnalyticsOptions.FromConfiguration(configuration));
        services.TryAddSingleton<IUsageAnalyticsService>(provider =>
            new UsageAnalyticsService(
                provider.GetRequiredService<IChatSessionStore>(),
                provider.GetService<IEmbeddingUsageStore>(),
                provider.GetService<IGenerationUsageStore>(),
                provider.GetService<IUsageRollupStore>(),
                provider.GetRequiredService<UsageAnalyticsOptions>(),
                provider.GetService<Lari.AI.Core.Agents.Ports.IAgentRegistry>()));

        services.TryAddSingleton(provider => new UsageRollupBuilder(
            provider.GetService<IEmbeddingUsageStore>(),
            provider.GetService<IGenerationUsageStore>(),
            provider.GetService<IChatSessionStore>(),
            provider.GetService<TimeProvider>()));
        services.TryAddSingleton<IUsageRollupAdminService>(provider => new UsageRollupAdminService(
            provider.GetService<IUsageRollupStore>(),
            provider.GetRequiredService<UsageAnalyticsOptions>(),
            provider.GetService<UsageLedgerOutbox>(),
            provider.GetService<ISecurityAuditStore>(),
            provider.GetService<TimeProvider>()));
        services.TryAddSingleton<IUsageRepricingService>(provider => new UsageRepricingService(
            provider.GetService<IEmbeddingUsageStore>(),
            provider.GetService<IEmbeddingPricingService>(),
            provider.GetService<IPricingService>(),
            provider.GetService<ICostCalculator>(),
            provider.GetService<IUsageRollupStore>(),
            provider.GetService<ISecurityAuditStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IUsageExportStateStore>(),
            provider.GetService<IGenerationUsageStore>(),
            provider.GetService<IMediaCostService>()));
        services.TryAddSingleton(provider => new UsageRetentionService(
            provider.GetService<IUsageRollupStore>(),
            provider.GetService<IEmbeddingUsageStore>(),
            provider.GetService<IGenerationUsageStore>(),
            provider.GetService<IUsageExportStateStore>(),
            provider.GetRequiredService<UsageAnalyticsOptions>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<UsageRetentionService>>()));
        // The job only does anything when rollups are enabled and the host has a rollup store (MongoDB or PostgreSQL).
        // Raw-row retention (Retention:RawDays above 0) runs inside it, after the rollup pass of each tenant.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, UsageRollupService>(provider => new UsageRollupService(
            provider.GetService<ITenantStore>(),
            provider.GetService<IUsageRollupStore>(),
            provider.GetRequiredService<UsageRollupBuilder>(),
            provider.GetRequiredService<UsageAnalyticsOptions>(),
            provider.GetService<IEmbeddingUsageStore>(),
            provider.GetService<IGenerationUsageStore>(),
            provider.GetService<Lari.AI.Core.Shared.Concurrency.IDistributedLockService>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<UsageRollupService>>(),
            provider.GetRequiredService<UsageRetentionService>())));

        if (!services.Any(descriptor =>
                descriptor.ServiceType == typeof(ModuleDescriptor)
                && descriptor.ImplementationInstance is ModuleDescriptor module
                && string.Equals(module.Name, "usage-analytics", StringComparison.OrdinalIgnoreCase)))
        {
            services.AddSingleton(new ModuleDescriptor(
                "usage-analytics",
                ModuleCategory.Analytics,
                "Usage Analytics"));
        }

        return services;
    }

    /// <summary>
    /// Adds the default pricing lookup and token-cost calculation services.
    /// This narrow registration is useful to hosts that compose the Web surface
    /// without enabling the complete billing and usage services.
    /// </summary>
    public static IServiceCollection AddLariCorePricingServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Bundled public list prices: the default source when no override or live provider price exists. An operator's price files
        // (Lari:Billing:CatalogPath, read from the BillingOptions when a host registered them) win per provider when they are newer.
        services.TryAddSingleton<IPricingCatalog>(provider => PricingCatalogFiles.Overlay(
            PricingCatalog.Embedded,
            provider.GetService<BillingOptions>()?.CatalogPath,
            provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Billing.PricingCatalog")));
        services.TryAddSingleton<IPricingService, PricingService>();
        services.TryAddSingleton<IPricingOverrideCache>(provider => provider.GetRequiredService<IPricingService>() as IPricingOverrideCache ?? NoPricingOverrideCache.Instance);
        services.TryAddSingleton<ICostCalculator, DefaultCostCalculator>();
        return services;
    }
}
