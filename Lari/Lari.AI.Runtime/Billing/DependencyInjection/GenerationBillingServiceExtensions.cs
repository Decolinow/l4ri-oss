using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers generation (image/video/voice) cost tracking —
/// <see cref="IGenerationCostCalculator"/> and <see cref="IGenerationUsageStore"/>
/// — independently of any module that consumes them. This keeps generation
/// usage and budget enforcement available to every host, while allowing a
/// host-specific or persisted implementation to replace the in-memory
/// fallback.
/// </summary>
public static class GenerationBillingServiceExtensions
{
    /// <summary>
    /// Registers the in-memory defaults via <c>TryAddSingleton</c>, so a
    /// host that has already registered a custom or persisted implementation
    /// of <see cref="IGenerationUsageStore"/> is unaffected — the existing
    /// registration wins, and this call becomes a no-op fallback.
    /// </summary>
    public static IServiceCollection AddGenerationCostTracking(this IServiceCollection services)
    {
        services.TryAddSingleton(new GenerationJobOptions());
        services.TryAddSingleton<IGenerationCostCalculator, DefaultGenerationCostCalculator>();
        services.TryAddSingleton<IGenerationUsageStore, InMemoryGenerationUsageStore>();
        // Submitted jobs: durable in a MongoDB or PostgreSQL host, process-local otherwise.
        services.TryAddSingleton<IGenerationJobLedger, InMemoryGenerationJobLedger>();
        // Media costing reads the same override-first resolver as chat pricing; IPricingService is the PricingService that implements it.
        services.TryAddSingleton<IMediaCostService>(provider => new DefaultMediaCostService(
            provider.GetService<IPricingSourceService>() ?? provider.GetService<IPricingService>() as IPricingSourceService,
            provider.GetService<ILogger<DefaultMediaCostService>>(),
            provider.GetService<LocalGpuCostOptions>()));
        services.TryAddSingleton<IGenerationUsageRecorder>(provider => new DefaultGenerationUsageRecorder(
            provider.GetRequiredService<IMediaCostService>(),
            provider.GetRequiredService<IGenerationUsageStore>(),
            provider.GetService<TimeProvider>()));
        // Automatic recording: the tenant-aware image, video, speech and avatar providers wrap their clients with this, so every
        // successful call is costed (override first) and written to the usage ledger. Replace it, or set
        // Lari:Billing:RecordGenerationUsage=false, to bill generation another way.
        services.TryAddSingleton<IGenerationUsageCapture>(provider => new DefaultGenerationUsageCapture(
            provider.GetRequiredService<IGenerationUsageRecorder>(),
            provider.GetService<BillingOptions>(),
            provider.GetService<IRunStore>(),
            provider.GetService<IBudgetService>(),
            provider.GetService<ILogger<DefaultGenerationUsageCapture>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetry>(),
            provider.GetService<IGenerationJobLedger>(),
            provider.GetService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>(),
            provider.GetRequiredService<GenerationJobOptions>(),
            provider.GetService<IMediaCostService>())
        {
            Guardrails = () => provider.GetService<Lari.AI.Core.Guardrails.Ports.IGuardrailEvaluator>(),
        });
        // The estimated cost of the jobs that were sent and not closed yet.
        services.TryAddSingleton<IPendingGenerationJobCostService>(provider => new PendingGenerationJobCostService(
            provider.GetRequiredService<IGenerationJobLedger>(),
            provider.GetRequiredService<IMediaCostService>()));
        // The sweep of overdue pending jobs: registered always, does nothing unless Lari:Billing:GenerationJobs:Enabled is true.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, GenerationJobSweepService>(
            provider => new GenerationJobSweepService(
                provider.GetRequiredService<IGenerationJobLedger>(),
                provider,
                provider.GetRequiredService<GenerationJobOptions>(),
                provider.GetService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>(),
                provider.GetService<TimeProvider>(),
                provider.GetService<ILogger<GenerationJobSweepService>>())));
        return services;
    }
}
