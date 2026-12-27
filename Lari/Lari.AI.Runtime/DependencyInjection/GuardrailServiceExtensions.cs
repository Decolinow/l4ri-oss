using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Guardrails;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the guardrails.</summary>
public static class GuardrailServiceExtensions
{
    /// <summary>
    /// Adds the guardrails to the runtime and the tool pipeline. They stay off until a policy sets a mode (<c>Lari:Guardrails:Mode</c>).
    /// A policy provider, audit sinks, a review queue, a judge, a decision model and local checks (register <b>all</b> of them, the
    /// built-in ones included) registered by the host are used.
    /// </summary>
    public static IServiceCollection AddLariGuardrails(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton<IGuardrailPolicyProvider>(new ConfigurationGuardrailPolicyProvider(configuration));
        services.TryAddSingleton<IGuardrailPatternValidator, GuardrailPatternValidator>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGuardrailAuditSink, LoggingGuardrailAuditSink>());
        services.TryAddSingleton(new GuardrailJudgeDefaults(
            Named(configuration["DefaultAgent:ChatClientName"]), Named(configuration["DefaultAgent:ModelId"])));
        services.TryAddSingleton<Lari.AI.Core.Runs.Domain.RunChannelMarks>();
        services.TryAddSingleton<IGuardrailEvaluator>(provider => new DefaultGuardrailEvaluator(
            provider.GetRequiredService<IGuardrailPolicyProvider>(),
            provider.GetServices<IGuardrailCheck>(),
            provider.GetService<IGuardrailDecisionModel>(),
            provider.GetService<IGuardrailJudge>()
                ?? (provider.GetService<IChatClientProvider>() is { } clients
                    ? new ChatClientGuardrailJudge(
                        clients,
                        provider.GetService<IModelCallUsageRecorder>(),
                        provider.GetService<GuardrailJudgeDefaults>(),
                        provider.GetService<IDefaultAgentProviderResolver>(),
                        provider.GetService<ILogger<ChatClientGuardrailJudge>>())
                    : null),
            provider.GetServices<IGuardrailAuditSink>(),
            provider.GetService<IGuardrailReviewQueue>(),
            provider.GetService<IModelCallUsageRecorder>(),
            provider.GetService<ILogger<DefaultGuardrailEvaluator>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IInjectionClassifier>(),
            provider.GetService<Lari.AI.Core.Runs.Domain.RunChannelMarks>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBeforeToolHook, GuardrailBeforeToolHook>());
        return services;

        static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
