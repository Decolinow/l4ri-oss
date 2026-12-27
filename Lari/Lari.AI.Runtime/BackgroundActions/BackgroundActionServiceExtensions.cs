using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>Registers background (detached) tool actions: the store, the service, the executor and their options.</summary>
public static class BackgroundActionServiceExtensions
{
    /// <summary>
    /// Registers background actions with the in-memory store unless a durable <see cref="IBackgroundActionStore"/> is registered (the
    /// MongoDB and PostgreSQL adapters register theirs). The options come from <c>Lari:Runtime:BackgroundActions</c> and an invalid
    /// value throws here, at startup. The executor runs as a hosted service unless <c>ExecutorEnabled</c> is false.
    /// </summary>
    public static IServiceCollection AddLariBackgroundActions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // A second call (a host that composes the runtime twice) must not start a second executor.
        var firstRegistration = !services.Any(descriptor => descriptor.ServiceType == typeof(BackgroundActionExecutor));
        services.TryAddSingleton(BackgroundActionOptions.FromConfiguration(configuration));
        services.TryAddSingleton<IBackgroundActionStore, InMemoryBackgroundActionStore>();
        services.TryAddSingleton(provider => new BackgroundActionNotifier(
            provider.GetRequiredService<IRunEventBus>(),
            provider.GetService<IAgentRunEventStore>(),
            provider.GetService<ISecurityAuditStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<BackgroundActionNotifier>>(),
            sequenceAllocator: provider.GetService<IRunEventSequenceAllocator>(),
            approvalObservers: provider.GetServices<IBackgroundApprovalObserver>()));
        services.TryAddSingleton<IBackgroundActionService>(provider => new BackgroundActionService(
            provider.GetRequiredService<IBackgroundActionStore>(),
            provider.GetRequiredService<BackgroundActionNotifier>(),
            provider.GetRequiredService<BackgroundActionOptions>(),
            provider.GetService<ISecretEncryptionService>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Lari.AI.Core.Runs.Domain.ToolApprovalOptions>(),
            provider.GetService<IRunStore>(),
            provider.GetServices<Lari.AI.Core.Tools.Ports.IApprovalAccessCheck>()));
        services.TryAddSingleton(provider => new BackgroundActionExecutor(
            provider.GetRequiredService<IBackgroundActionStore>(),
            provider.GetRequiredService<BackgroundActionNotifier>(),
            provider.GetRequiredService<BackgroundActionOptions>(),
            provider.GetRequiredService<IToolCallPipeline>(),
            provider.GetRequiredService<IToolRegistry>(),
            provider.GetService<IAgentRegistry>(),
            provider.GetService<IAgentAccessPolicy>(),
            provider.GetService<ITenantStore>(),
            provider.GetService<IBudgetService>(),
            provider.GetService<ISecretEncryptionService>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<BackgroundActionExecutor>>(),
            provider.GetService<IUserAccessStore>(),
            provider.GetService<ITenantMembershipStore>()));
        if (firstRegistration)
        {
            services.AddSingleton<IHostedService>(provider => new BackgroundActionExecutorHost(
                provider, provider.GetService<ILogger<BackgroundActionExecutorHost>>()));
        }

        return services;
    }
}

/// <summary>
/// Starts the executor with the host. A composition that registers the runtime without the tool pipeline cannot run actions; it starts
/// without the executor (and says so) instead of failing the whole host.
/// </summary>
internal sealed class BackgroundActionExecutorHost(IServiceProvider provider, ILogger<BackgroundActionExecutorHost>? logger) : IHostedService
{
    private BackgroundActionExecutor? _executor;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _executor = provider.GetRequiredService<BackgroundActionExecutor>();
        }
        catch (InvalidOperationException exception)
        {
            logger?.LogWarning(exception, "The background action executor was not started: a service it needs is not registered.");
            return Task.CompletedTask;
        }

        return _executor.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => _executor is null ? Task.CompletedTask : _executor.StopAsync(cancellationToken);
}
