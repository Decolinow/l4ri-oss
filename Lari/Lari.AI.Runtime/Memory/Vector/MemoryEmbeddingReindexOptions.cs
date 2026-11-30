using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>The settings of the re-embedding and backfill service (<c>Memory:EmbeddingReindex:*</c>).</summary>
public sealed class MemoryEmbeddingReindexOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Memory:EmbeddingReindex";

    /// <summary>When false no service runs: a started run waits (the queued vector jobs are still processed by the vector job worker).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long the service sleeps when no run is due.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many live memories one page of the enumeration reads and queues (1..300).</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>How long a claimed run is owned by one instance while it enumerates; an expired lease is claimed again, so a crashed instance never blocks a run.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The most jobs per second the enumeration queues (0 is unbounded). The embedding calls themselves are bounded by <c>Memory:VectorJobs</c>.</summary>
    public int MaxEnqueuePerSecond { get; set; } = 200;

    /// <summary>How long the run is left alone between two looks at the progress of its jobs while it waits for them (the lease is held that long).</summary>
    public TimeSpan DrainCheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after the enumeration started the catch-up pass waits before it looks for the memories saved meanwhile. It must exceed the
    /// lifetime of the embedding profile cache (30 seconds): an instance with an older answer does not yet queue the jobs of the new generation.
    /// </summary>
    public TimeSpan CatchUpDelay { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How far before the start of the enumeration the catch-up pass looks (a margin for clock differences between instances).</summary>
    public TimeSpan CatchUpMargin { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long the old generation is kept after the switch, so an instance that still has the old profile cached does not search a dropped collection.</summary>
    public TimeSpan OldGenerationGrace { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How long a generation whose drop failed waits before the next attempt.</summary>
    public TimeSpan PurgeRetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Binds the <c>Memory:EmbeddingReindex</c> section.</summary>
    public static MemoryEmbeddingReindexOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MemoryEmbeddingReindexOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key when a value is outside its range, so a bad setting stops the host at start.</summary>
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero || LeaseDuration <= TimeSpan.Zero || DrainCheckInterval <= TimeSpan.Zero
            || CatchUpDelay < TimeSpan.Zero || CatchUpMargin < TimeSpan.Zero || OldGenerationGrace < TimeSpan.Zero || PurgeRetryInterval < TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "Memory:EmbeddingReindex: PollInterval, LeaseDuration and DrainCheckInterval must be positive; CatchUpDelay, CatchUpMargin and OldGenerationGrace must not be negative.");
        }

        if (PageSize is < 1 or > 300 || MaxEnqueuePerSecond is < 0 or > 100_000)
        {
            throw new InvalidOperationException("Memory:EmbeddingReindex: PageSize must be 1..300 and MaxEnqueuePerSecond 0..100000.");
        }
    }
}
