using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

// The read-only exploration port, answered from the same in-process documents the store searches. Entities are one per
// (tenant, normalized name), as in the Neo4j graph; a "mention" is a chunk that lists the entity.
public sealed partial class InMemoryGraphDocumentStore : IGraphExplorer
{
    private const int MaxTypes = 50;
    private const int ExcerptLength = 200;

    private IReadOnlyList<GraphDocument> DocumentsOf(string tenantId)
        => _tenantDocuments.TryGetValue(tenantId, out var docs) ? docs.Values.ToArray() : [];

    private sealed record Mention(GraphDocument Document, GraphChunk Chunk, GraphEntity Entity);

    private static IEnumerable<Mention> MentionsOf(IEnumerable<GraphDocument> documents)
        => documents.SelectMany(document => document.Chunks.SelectMany(chunk =>
            (chunk.Entities ?? []).DistinctBy(entity => entity.NormalizedName, StringComparer.Ordinal)
                .Select(entity => new Mention(document, chunk, entity))));

    /// <inheritdoc />
    public Task<GraphSummary> GetSummaryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var documents = DocumentsOf(tenantId);
        var mentions = MentionsOf(documents).ToList();
        var entities = mentions.GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .Select(group => group.First().Entity)
            .ToList();
        var types = entities
            .GroupBy(entity => entity.Type ?? string.Empty, StringComparer.Ordinal)
            .Select(group => new GraphTypeCount(group.Key, group.Count()))
            .OrderByDescending(item => item.Count).ThenBy(item => item.Type, StringComparer.Ordinal)
            .Take(MaxTypes)
            .ToList();
        return Task.FromResult(new GraphSummary(
            entities.Count, mentions.Count, documents.Count, documents.Sum(document => document.Chunks.Count), types));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntitySummary>> SearchEntitiesAsync(
        string tenantId, string? query, string? type, int limit, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (limit < 1) return Task.FromResult<IReadOnlyList<GraphEntitySummary>>([]);
        var needle = query?.Trim();
        var wantedType = type?.Trim();
        IReadOnlyList<GraphEntitySummary> result = MentionsOf(DocumentsOf(tenantId))
            .GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .Select(group => ToSummary(group.First().Entity, group.Count()))
            .Where(entity => string.IsNullOrEmpty(needle)
                || entity.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entity.NormalizedName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Where(entity => string.IsNullOrEmpty(wantedType) || string.Equals(entity.Type, wantedType, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entity => entity.Mentions).ThenBy(entity => entity.Name, StringComparer.Ordinal)
            .ThenBy(entity => entity.Id, StringComparer.Ordinal)
            .Skip(Math.Max(0, offset))
            .Take(limit)
            .ToList();
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task<GraphEntityDetail?> GetEntityAsync(
        string tenantId, string entityId, int neighborLimit, int sourceLimit, CancellationToken cancellationToken = default)
    {
        var mentions = MentionsOf(DocumentsOf(tenantId)).ToList();
        var center = mentions.FirstOrDefault(m => string.Equals(m.Entity.Id, entityId, StringComparison.Ordinal));
        if (center is null) return Task.FromResult<GraphEntityDetail?>(null);

        var key = center.Entity.NormalizedName;
        var own = mentions.Where(m => string.Equals(m.Entity.NormalizedName, key, StringComparison.Ordinal)).ToList();
        var ownChunks = own.Select(m => m.Chunk.Id).ToHashSet(StringComparer.Ordinal);
        var counts = mentions.GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var neighbors = mentions
            .Where(m => ownChunks.Contains(m.Chunk.Id) && !string.Equals(m.Entity.NormalizedName, key, StringComparison.Ordinal))
            .GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .Select(group => new GraphNeighbor(
                ToSummary(group.First().Entity, counts[group.Key]), group.Select(m => m.Chunk.Id).Distinct(StringComparer.Ordinal).Count()))
            .OrderByDescending(n => n.SharedChunks).ThenBy(n => n.Entity.Name, StringComparer.Ordinal)
            .ThenBy(n => n.Entity.Id, StringComparer.Ordinal)
            .ToList();
        var sources = own
            .OrderBy(m => m.Document.Title, StringComparer.Ordinal).ThenBy(m => m.Chunk.ChunkIndex).ThenBy(m => m.Chunk.Id, StringComparer.Ordinal)
            .Select(m => new GraphEntitySource(
                m.Document.Id.ToString(), m.Document.Title, m.Chunk.Id, m.Chunk.ChunkIndex,
                m.Chunk.Content.Length <= ExcerptLength ? m.Chunk.Content : m.Chunk.Content[..ExcerptLength]))
            .ToList();

        return Task.FromResult<GraphEntityDetail?>(new GraphEntityDetail(
            ToSummary(center.Entity, own.Count),
            neighbors.Take(Math.Max(0, neighborLimit)).ToList(), neighbors.Count,
            sources.Take(Math.Max(0, sourceLimit)).ToList(), sources.Count));
    }

    /// <inheritdoc />
    public Task<GraphCollectionView> GetCollectionGraphAsync(
        string tenantId, Guid collectionId, int documentOffset, int documentLimit, CancellationToken cancellationToken = default)
    {
        var documents = DocumentsOf(tenantId).Where(document => document.CollectionId == collectionId).ToList();
        var mentions = MentionsOf(documents).ToList();
        var page = documents
            .OrderBy(document => document.Id.ToString(), StringComparer.Ordinal)
            .Skip(Math.Max(0, documentOffset))
            .Take(Math.Max(0, documentLimit))
            .Select(document => new GraphCollectionDocument(
                document.Id,
                document.Chunks.Count,
                MentionsOf([document]).Select(m => m.Entity.NormalizedName).Distinct(StringComparer.Ordinal).Count()))
            .ToList();
        return Task.FromResult(new GraphCollectionView(
            mentions.Select(m => m.Entity.NormalizedName).Distinct(StringComparer.Ordinal).Count(),
            mentions.Count,
            documents.Count,
            documents.Sum(document => document.Chunks.Count),
            page));
    }

    /// <inheritdoc />
    public Task<GraphDocumentView?> GetDocumentGraphAsync(
        string tenantId, Guid documentId, int entityLimit, CancellationToken cancellationToken = default)
    {
        var document = DocumentsOf(tenantId).FirstOrDefault(candidate => candidate.Id == documentId);
        if (document is null) return Task.FromResult<GraphDocumentView?>(null);

        var mentions = MentionsOf([document]).ToList();
        var perChunk = mentions.GroupBy(m => m.Chunk.ChunkIndex).ToDictionary(group => group.Key, group => group.Count());
        var chunkCounts = document.Chunks
            .OrderBy(chunk => chunk.ChunkIndex)
            .Take(GraphDocumentView.MaxChunks)
            .Select(chunk => new GraphChunkEntityCount(chunk.ChunkIndex, perChunk.GetValueOrDefault(chunk.ChunkIndex)))
            .ToList();
        var top = mentions
            .GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .Select(group => ToSummary(group.First().Entity, group.Count()))
            .OrderByDescending(entity => entity.Mentions).ThenBy(entity => entity.Name, StringComparer.Ordinal)
            .ThenBy(entity => entity.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, entityLimit))
            .ToList();
        return Task.FromResult<GraphDocumentView?>(new GraphDocumentView(document.Id, document.CollectionId, chunkCounts, top));
    }

    /// <inheritdoc />
    public Task<GraphChunkView?> GetChunkAsync(
        string tenantId, string chunkId, int neighborLimit, CancellationToken cancellationToken = default)
    {
        var documents = DocumentsOf(tenantId);
        var owner = documents.FirstOrDefault(document => document.Chunks.Any(chunk => string.Equals(chunk.Id, chunkId, StringComparison.Ordinal)));
        var chunk = owner?.Chunks.First(candidate => string.Equals(candidate.Id, chunkId, StringComparison.Ordinal));
        if (owner is null || chunk is null) return Task.FromResult<GraphChunkView?>(null);

        var mentions = MentionsOf(documents).ToList();
        var counts = mentions.GroupBy(m => m.Entity.NormalizedName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var own = mentions.Where(m => string.Equals(m.Chunk.Id, chunkId, StringComparison.Ordinal)).ToList();
        var ownKeys = own.Select(m => m.Entity.NormalizedName).ToHashSet(StringComparer.Ordinal);

        var entities = own
            .Select(m => ToSummary(m.Entity, counts[m.Entity.NormalizedName]))
            .OrderByDescending(entity => entity.Mentions).ThenBy(entity => entity.Name, StringComparer.Ordinal)
            .ThenBy(entity => entity.Id, StringComparer.Ordinal)
            .Take(GraphChunkView.MaxEntities)
            .ToList();
        var related = mentions
            .Where(m => !string.Equals(m.Chunk.Id, chunkId, StringComparison.Ordinal) && ownKeys.Contains(m.Entity.NormalizedName))
            .GroupBy(m => m.Chunk.Id, StringComparer.Ordinal)
            .Select(group => new { Mention = group.First(), Shared = group.Count() })
            .OrderByDescending(item => item.Shared)
            .ThenBy(item => item.Mention.Document.Id.ToString(), StringComparer.Ordinal).ThenBy(item => item.Mention.Chunk.ChunkIndex)
            .Take(Math.Max(0, neighborLimit))
            .Select(item => new GraphRelatedChunk(
                item.Mention.Chunk.Id, item.Mention.Chunk.ChunkIndex, item.Mention.Document.Id,
                item.Mention.Chunk.Content.Length <= ExcerptLength ? item.Mention.Chunk.Content : item.Mention.Chunk.Content[..ExcerptLength],
                item.Shared))
            .ToList();
        return Task.FromResult<GraphChunkView?>(new GraphChunkView(chunk.Id, chunk.ChunkIndex, owner.Id, chunk.Content, entities, related));
    }

    private static GraphEntitySummary ToSummary(GraphEntity entity, int mentions)
        => new(entity.Id, entity.Name, entity.Type ?? string.Empty, entity.NormalizedName, mentions);
}
