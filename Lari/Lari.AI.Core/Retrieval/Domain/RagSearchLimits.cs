namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Limits shared by every retrieval search entry point.</summary>
public static class RagSearchLimits
{
    /// <summary>The largest number of results one search returns; a configured MaxResults above it is rejected on save and clamped at search time.</summary>
    public const int MaxResultsCeiling = 20;
}
