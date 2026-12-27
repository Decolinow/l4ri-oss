namespace Lari.AI.Core.Memory.Vector;

/// <summary>
/// The tenant's choice of embedding for the vector tier of the memory, kept in the tenant memory policy
/// (<c>MemoryGovernancePolicy.Embedding</c>). Every field is optional: an unset field falls back to the host default
/// (<c>Rag:DefaultEmbeddingModule</c>, <c>Memory:EmbeddingDimensions</c>). A change that would put vectors of another model next to the
/// vectors already stored is refused until the memories are re-embedded (see <see cref="MemoryEmbeddingState"/>).
/// </summary>
/// <param name="Module">The embedding module (canonical module name); null follows the host default module.</param>
/// <param name="Model">The model id passed to the embedding module as the model of the request; null is the module's own configured model.</param>
/// <param name="Dimensions">The length of the vectors the model returns; null is the host setting.</param>
public sealed record MemoryEmbeddingPolicy(
    string? Module = null,
    string? Model = null,
    int? Dimensions = null)
{
    /// <summary>Longest module or model name, in characters.</summary>
    public const int MaxNameLength = 200;
    /// <summary>Smallest vector length.</summary>
    public const int MinDimensions = 1;
    /// <summary>Largest vector length.</summary>
    public const int MaxDimensions = 8192;

    /// <summary>A policy that overrides nothing.</summary>
    public static MemoryEmbeddingPolicy Inherit { get; } = new();

    /// <summary>True when no field overrides the host.</summary>
    public bool IsDefault
        => string.IsNullOrWhiteSpace(Module) && string.IsNullOrWhiteSpace(Model) && Dimensions is null;
}

/// <summary>
/// The embedding the vectors of a tenant's memories were made with, as recorded when the first vector was written. A generation number
/// identifies it: the vector collection of a tenant is <c>lari_memory_t_&lt;hash&gt;</c> for generation 0 and
/// <c>lari_memory_t_&lt;hash&gt;_g&lt;N&gt;</c> for a later one, so the vectors of two models never share a collection.
/// </summary>
/// <param name="Module">The embedding module the vectors came from; null is the host generator.</param>
/// <param name="Model">The model id the request carried; null is the module's configured model.</param>
/// <param name="Dimensions">The vector length of the collections of this generation.</param>
/// <param name="Generation">0 for the first profile of the tenant, increased by every completed re-embedding.</param>
public sealed record MemoryEmbeddingProfile(string? Module, string? Model, int Dimensions, int Generation)
{
    /// <summary>True when <paramref name="other"/> embeds with the same module, model and length (the generation is not part of the identity).</summary>
    public bool SameEmbedding(MemoryEmbeddingProfile other)
        => string.Equals(Module ?? string.Empty, other.Module ?? string.Empty, StringComparison.OrdinalIgnoreCase)
           && string.Equals(Model ?? string.Empty, other.Model ?? string.Empty, StringComparison.OrdinalIgnoreCase)
           && Dimensions == other.Dimensions;

    /// <summary>A short description of the module, model and vector length, for messages.</summary>
    public string Describe()
        => $"{(string.IsNullOrWhiteSpace(Module) ? "host default" : Module)} / {(string.IsNullOrWhiteSpace(Model) ? "module default model" : Model)} / {Dimensions} dimensions";
}

/// <summary>The state of a re-embedding run.</summary>
public enum MemoryReindexState
{
    /// <summary>Queued, no worker has started it.</summary>
    Pending,

    /// <summary>A worker enumerates the memories and the vector jobs embed them.</summary>
    Running,

    /// <summary>Every memory is embedded in the target generation and the tenant uses it.</summary>
    Completed,

    /// <summary>Cancelled by an administrator: the target generation was dropped and the active profile is unchanged.</summary>
    Cancelled,

    /// <summary>Stopped by an error that a retry does not fix (see <see cref="MemoryReindexRun.ErrorCode"/>).</summary>
    Failed
}

/// <summary>What a re-embedding run does.</summary>
public enum MemoryReindexMode
{
    /// <summary>Re-embeds every live memory into a new generation with another model, then switches the tenant to it.</summary>
    Reindex,

    /// <summary>Embeds the live memories that are missing from the vector tier (written before it was enabled) into the active generation.</summary>
    Backfill
}

/// <summary>One re-embedding (or backfill) run of a tenant and its progress. The counts of the jobs themselves come from the job store.</summary>
public sealed record MemoryReindexRun(
    string Id,
    MemoryReindexMode Mode,
    MemoryEmbeddingProfile Target,
    MemoryReindexState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string StartedBy)
{
    /// <summary>How many live memories the enumeration has queued so far.</summary>
    public long Enqueued { get; init; }

    /// <summary>The keyset position of the enumeration of the live memories (opaque to everything but the worker); null before the first page.</summary>
    public string? Cursor { get; init; }

    /// <summary>True once the enumeration reached the end: the run completes when no job of its generation is waiting.</summary>
    public bool EnumerationDone { get; init; }

    /// <summary>Whether an administrator asked to cancel the run.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>When the enumeration read its first page. Memories saved after this instant on an instance that had not yet learned about the run are found by the catch-up pass.</summary>
    public DateTimeOffset? EnumerationStartedAt { get; init; }

    /// <summary>True once the catch-up pass (a second look at the memories newer than <see cref="EnumerationStartedAt"/>) has been made; the switch to the target profile waits for it.</summary>
    public bool CatchUpDone { get; init; }

    /// <summary>When the worker's lease on the run ends; <c>null</c> when it is not claimed.</summary>
    public DateTimeOffset? LeaseUntil { get; init; }

    /// <summary>When the run ended; <c>null</c> while it is active.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>A code such as <c>jobs_dead</c> or <c>vector_store_unavailable</c>; never text from a memory.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>True while the run is pending or running.</summary>
    public bool IsActive => State is MemoryReindexState.Pending or MemoryReindexState.Running;
}

/// <summary>
/// A generation whose vector collections must be dropped for every user of the tenant, from <see cref="NotBefore"/> on: the old generation
/// after a switch (an instance with a cached profile may still read it for a short while) and the target of a cancelled or abandoned
/// re-embedding (a worker mid-embedding may recreate it). The entry stays in the state until the drop succeeded, so a failure or a restart
/// is retried; meanwhile the erasure of a memory removes its point from the generation too.
/// </summary>
public sealed record MemoryGenerationPurge(int Generation, DateTimeOffset NotBefore);

/// <summary>The durable embedding state of one tenant: the profile in force and the current or last run.</summary>
public sealed record MemoryEmbeddingState(
    string TenantId,
    MemoryEmbeddingProfile? Active,
    MemoryReindexRun? Run,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Generations still to drop (see <see cref="MemoryGenerationPurge"/>); null or empty when none. A state written before the field existed has none.</summary>
    public IReadOnlyList<MemoryGenerationPurge>? PendingPurges { get; init; }

    /// <summary>The state with <paramref name="purge"/> added (an entry of the same generation is replaced, the earlier due time kept).</summary>
    public MemoryEmbeddingState WithPurge(MemoryGenerationPurge purge)
    {
        var current = PendingPurges ?? [];
        var existing = current.FirstOrDefault(item => item.Generation == purge.Generation);
        var merged = current.Where(item => item.Generation != purge.Generation)
            .Append(existing is not null && existing.NotBefore < purge.NotBefore ? existing : purge)
            .OrderBy(item => item.Generation)
            .ToArray();
        return this with { PendingPurges = merged };
    }
}

/// <summary>
/// Thrown when an embedding change would corrupt the recall of existing memories: the tenant holds vectors of another model or length,
/// and only a re-embedding run changes that.
/// </summary>
public sealed class MemoryEmbeddingChangeRefusedException(string message) : InvalidOperationException(message)
{
    /// <summary>Stable error code of the refusal.</summary>
    public const string Code = "memory_embedding_change_requires_reindex";
}
