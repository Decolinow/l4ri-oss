namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A named entity extracted from a chunk. <see cref="NormalizedName"/> is
/// the tenant-scoped deduplication key used to <c>MERGE</c> one <c>:Entity</c>
/// node per normalized spelling; <see cref="Id"/> is deterministic so repeated
/// extraction runs converge on the same node.
/// </summary>
public sealed record GraphEntity(
    string Id,
    string Name,
    string Type,
    string NormalizedName);
