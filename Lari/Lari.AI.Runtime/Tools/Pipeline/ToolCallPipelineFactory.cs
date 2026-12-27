using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// Builds the registered <see cref="IToolCallPipeline"/>. Optional collaborators fall back to the same defaults the
/// runtime uses when it is constructed by hand.
/// </summary>
internal static class ToolCallPipelineFactory
{
    public static IToolCallPipeline Create(IServiceProvider provider)
        => new DefaultToolCallPipeline(
            provider.GetRequiredService<IToolInvoker>(),
            provider.GetService<IToolRegistry>(),
            provider.GetService<ILariAuthorizationService>() ?? new DefaultAuthorizationService(),
            provider.GetService<IRunStepIdempotencyStore>() ?? new InMemoryRunStepIdempotencyStore(),
            provider.GetService<IToolOutputMaterializer>() ?? new DefaultToolOutputMaterializer(),
            provider.GetService<RuntimeLimits>() ?? RuntimeLimits.Default,
            preflights: provider.GetServices<IToolPreflight>(),
            beforeToolHooks: provider.GetServices<IBeforeToolHook>(),
            beforeToolHookOptions: provider.GetService<BeforeToolHookOptions>(),
            logger: provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger(typeof(DefaultToolCallPipeline).FullName!),
            limiter: provider.GetService<IToolCallLimiter>(),
            guardrails: provider.GetService<Lari.AI.Core.Guardrails.Ports.IGuardrailEvaluator>());
}
