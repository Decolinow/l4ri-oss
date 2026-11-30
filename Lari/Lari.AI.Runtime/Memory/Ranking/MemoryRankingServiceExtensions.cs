using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Fusion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>Registers the memory ranking services.</summary>
public static class MemoryRankingServiceExtensions
{
    /// <summary>
    /// Registers the five ranking strategies of the memory search: ScoreMerge, RecencyImportance, ReciprocalRankFusion, WeightedFusion
    /// and GraphBoosted (the base ranking of the graph recall boost).
    /// </summary>
    public static IServiceCollection AddLariMemoryRanking(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryResultRanker, ScoreMergeRanker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryResultRanker, RecencyImportanceRanker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryResultRanker, ReciprocalRankFusionMemoryRanker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryResultRanker, WeightedFusionMemoryRanker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryResultRanker, GraphBoostedMemoryRanker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFusionStrategy, ReciprocalRankFusion>());
        services.TryAddSingleton<FusedMemoryRanker>();
        return services;
    }
}
