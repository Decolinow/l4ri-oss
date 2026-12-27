using Lari.AI.Core.Evaluation.Ports;
using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Registers the evaluation engine.</summary>
public static class EvaluationServiceExtensions
{
    /// <summary>
    /// Registers the job service and the in-memory evaluation store. A host that keeps evaluation data registers its own
    /// <see cref="IEvalStore"/> first, or replaces this one.
    /// </summary>
    public static IServiceCollection AddLariEvaluation(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IEvalStore, InMemoryEvalStore>();
        services.TryAddSingleton<EvalJobService>();
        return services;
    }
}
