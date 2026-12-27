namespace Lari.AI.Core.Prompts.Domain;

/// <summary>
/// Keys of the framework's own prompts. A prompt of the catalog with one of these keys replaces the built-in instructions;
/// without one the built-in text is used. The parts that protect against instructions hidden in conversation data are always added.
/// </summary>
public static class CorePromptKeys
{
    /// <summary>Instructions of the summary that stands for the older part of a conversation.</summary>
    public const string HistorySummary = "core.history-summary";

    /// <summary>Instructions of the summary written when a request has to be compacted.</summary>
    public const string CompactionSummary = "core.compaction-summary";

    /// <summary>Rules of what the memory graph extracts from a memory; the data guard, the vocabulary and the answer format are always added.</summary>
    public const string MemoryGraphExtraction = "core.memory-graph-extraction";

    /// <summary>Rules of what the memory graph verification accepts as stated by a memory; the data guard and the answer format are always added.</summary>
    public const string MemoryGraphVerification = "core.memory-graph-verification";
}
