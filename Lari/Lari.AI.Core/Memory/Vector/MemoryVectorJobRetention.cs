namespace Lari.AI.Core.Memory.Vector;

/// <summary>How long finished vector jobs stay visible before the worker purges them.</summary>
public static class MemoryVectorJobRetention
{
    /// <summary>Dead jobs stay listed (and can be requeued) for 7 days.</summary>
    public static readonly TimeSpan Dead = TimeSpan.FromDays(7);

    /// <summary>Done jobs are kept for 1 day, for the progress counts of a run.</summary>
    public static readonly TimeSpan Done = TimeSpan.FromDays(1);
}
