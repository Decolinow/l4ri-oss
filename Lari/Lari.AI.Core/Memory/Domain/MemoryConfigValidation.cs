namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// The validation of the retrieval settings of a memory policy, shared by the template route and the tenant and agent ranking route
/// so both refuse the same values with the same message.
/// </summary>
public static class MemoryConfigValidation
{
    /// <summary>
    /// Returns the first error of <paramref name="config"/>, or <see langword="null"/> when it is acceptable.
    /// </summary>
    /// <param name="config">The settings to check.</param>
    /// <param name="registeredChatClients">The names of the registered chat clients; null skips the check of <c>RerankModelId</c>.</param>
    /// <param name="requireTiers">True for a template, which lists its tiers itself (an empty list would make every search return nothing).</param>
    public static string? Validate(
        MemoryConfig config,
        IReadOnlyCollection<string>? registeredChatClients = null,
        bool requireTiers = false)
    {
        if (requireTiers && (config.ActiveTiers is null || config.ActiveTiers.Count == 0))
        {
            return "ActiveTiers must list at least one tier.";
        }

        if (!Enum.IsDefined(config.Strategy))
        {
            return $"Unknown ranking strategy '{(int)config.Strategy}'. Valid values: {string.Join(", ", Enum.GetNames<MemoryRankingStrategyKind>())}.";
        }

        if (config.TopKPerBackend is < 1 or > MemoryRetrievalLimits.MaxTopKPerBackend)
        {
            return $"TopKPerBackend must be between 1 and {MemoryRetrievalLimits.MaxTopKPerBackend}.";
        }

        if (config.FinalTopK is < 1 or > MemoryRetrievalLimits.MaxFinalTopK)
        {
            return $"FinalTopK must be between 1 and {MemoryRetrievalLimits.MaxFinalTopK}.";
        }

        if (config.MinScore is { } minScore && (!double.IsFinite(minScore) || minScore < 0 || minScore > 1))
        {
            return "MinScore must be between 0 and 1 when provided.";
        }

        if (config.AutoInjectMinScore is { } injectFloor && (!double.IsFinite(injectFloor) || injectFloor < 0 || injectFloor > 1))
        {
            return "AutoInjectMinScore must be between 0 and 1 when provided.";
        }

        if (!double.IsFinite(config.RecencyHalfLifeHours) || config.RecencyHalfLifeHours < 0)
        {
            return "RecencyHalfLifeHours must not be negative.";
        }

        if (!double.IsFinite(config.ImportanceWeight) || config.ImportanceWeight < 0 || config.ImportanceWeight > 1)
        {
            return "ImportanceWeight must be between 0 and 1.";
        }

        if (config.AutoInjectTokenBudget is { } budget
            && (budget < 1 || budget > MemoryRetrievalLimits.MaxAutoInjectTokenBudget))
        {
            return $"AutoInjectTokenBudget must be between 1 and {MemoryRetrievalLimits.MaxAutoInjectTokenBudget} tokens when provided.";
        }

        if (config.RrfK is { } rrfK && (rrfK < MemoryRetrievalLimits.MinRrfK || rrfK > MemoryRetrievalLimits.MaxRrfK))
        {
            return $"RrfK must be between {MemoryRetrievalLimits.MinRrfK} and {MemoryRetrievalLimits.MaxRrfK}.";
        }

        if (config.RerankCandidates is { } candidates
            && (candidates < 1 || candidates > MemoryRetrievalLimits.MaxRerankCandidates))
        {
            return $"RerankCandidates must be between 1 and {MemoryRetrievalLimits.MaxRerankCandidates}.";
        }

        var weightsError = ValidateTierWeights(config.TierWeights, config.ActiveTiers, requireTiers);
        if (weightsError is not null)
        {
            return weightsError;
        }

        if (registeredChatClients is not null
            && !string.IsNullOrWhiteSpace(config.RerankModelId)
            && !registeredChatClients.Any(name => name.Equals(config.RerankModelId.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            var known = registeredChatClients.Count == 0 ? "none" : string.Join(", ", registeredChatClients);
            return $"RerankModelId '{config.RerankModelId.Trim()}' is not a registered chat client. Registered clients: {known}.";
        }

        return null;
    }

    /// <summary>Returns an error when the tier weights name an unknown tier, hold a value outside 0..1 or leave every active tier at weight 0.</summary>
    public static string? ValidateTierWeights(
        IReadOnlyDictionary<string, double>? weights,
        IReadOnlyList<MemoryTierKind>? activeTiers = null,
        bool checkActiveTiers = false)
    {
        if (weights is null || weights.Count == 0)
        {
            return null;
        }

        foreach (var (key, value) in weights)
        {
            if (!MemoryRetrievalLimits.TierWeightKeys.Contains(key, StringComparer.Ordinal))
            {
                return $"TierWeights has an unknown tier '{key}'. Valid keys: {string.Join(", ", MemoryRetrievalLimits.TierWeightKeys)}.";
            }

            if (!double.IsFinite(value) || value < 0 || value > 1)
            {
                return $"The TierWeights value of '{key}' must be between 0 and 1.";
            }
        }

        if (checkActiveTiers && activeTiers is { Count: > 0 })
        {
            // A tier without a weight takes its default, which is positive.
            var anyPositive = activeTiers.Any(tier => !weights.TryGetValue(TierKey(tier), out var weight) || weight > 0);
            if (!anyPositive)
            {
                return "TierWeights must give at least one active tier a weight above 0.";
            }
        }

        return null;
    }

    /// <summary>Folds the tier names of submitted weights to the canonical lower case (the last value of a repeated tier wins); null when there are none.</summary>
    public static IReadOnlyDictionary<string, double>? NormalizeTierWeights(IReadOnlyDictionary<string, double>? weights)
    {
        if (weights is null || weights.Count == 0)
        {
            return null;
        }

        var normalized = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in weights)
        {
            normalized[(key ?? string.Empty).Trim().ToLowerInvariant()] = value;
        }

        return normalized;
    }

    /// <summary>The key of a tier in the tier weights and in the per-tier search results.</summary>
    public static string TierKey(MemoryTierKind tier) => tier switch
    {
        MemoryTierKind.Vector => MemoryRetrievalLimits.TierVector,
        MemoryTierKind.Graph => MemoryRetrievalLimits.TierGraph,
        _ => MemoryRetrievalLimits.TierFullText
    };
}
