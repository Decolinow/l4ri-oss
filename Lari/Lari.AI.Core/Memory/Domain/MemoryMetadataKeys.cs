namespace Lari.AI.Core.Memory.Domain;

/// <summary>Names of the fields a memory is stored under in the metadata of the vector tier. They are the stored contract: renaming one orphans existing vectors.</summary>
public static class MemoryMetadataKeys
{
    /// <summary>The memory id.</summary>
    public const string MemoryId = "memory_id";
    /// <summary>The owning tenant.</summary>
    public const string TenantId = "tenant_id";
    /// <summary>The owning user; searches filter on it.</summary>
    public const string UserId = "user_id";
    /// <summary>The session the memory was saved in.</summary>
    public const string SessionId = "session_id";
    /// <summary>The run that saved the memory.</summary>
    public const string RunId = "run_id";
    /// <summary>The category label.</summary>
    public const string Category = "category";
    /// <summary>Importance, 1 to 5.</summary>
    public const string Importance = "importance";
    /// <summary>Why the memory was saved.</summary>
    public const string Reason = "reason";
    /// <summary>Creation time, ISO 8601 round-trip format ("O").</summary>
    public const string CreatedAt = "created_at";
    /// <summary>Where the memory came from; the agent tool writes <c>agent_tool</c>.</summary>
    public const string Source = "source";
    /// <summary>The references of the memory, comma separated; empty when there are none.</summary>
    public const string References = "references";
    /// <summary>The tags of the memory.</summary>
    public const string Tags = "tags";
}
