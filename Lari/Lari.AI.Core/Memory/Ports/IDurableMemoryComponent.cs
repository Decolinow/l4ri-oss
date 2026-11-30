namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Marks an adapter that keeps memory data outside the process: the MongoDB and PostgreSQL full-text backends, a vector store such as
/// Qdrant (and the factory that builds one), the Neo4j graph. The audit store is the index every user listing, export and erasure of
/// memories works from, so a host that has any durable memory component must have a durable audit store too: after a restart an
/// in-process audit store knows none of the memories the durable components still hold, and they could no longer be listed or erased.
/// The startup check of the memory runtime refuses such a host unless <c>Memory:Audit:RequireDurable</c> is false.
/// A marker on the adapters, not a list of type names, so a new adapter only has to implement it.
/// </summary>
public interface IDurableMemoryComponent
{
    /// <summary>A short name for the message of the startup check, for example <c>PostgreSQL full-text memory</c>.</summary>
    string DurableComponentName { get; }
}
