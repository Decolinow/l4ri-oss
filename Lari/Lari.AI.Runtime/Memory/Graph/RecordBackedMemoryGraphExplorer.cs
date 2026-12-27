using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// The read side of the memory graph for every store: loads the derived records of one user from an
/// <see cref="IMemoryGraphRecordSource"/> and does the filtering, aggregation, hints and ranking here, once. An edge of the drawn
/// graph keys on the relation type and the polarity, so an affirmed and a negated relation of the same pair are two edges. A store
/// only has to return the records of one tenant and user, which keeps the isolation rule in one place.
/// </summary>
public sealed class RecordBackedMemoryGraphExplorer(IMemoryGraphRecordSource source) : IMemoryGraphExplorer
{
    /// <summary>The most memory records of one user the explorer reads for a view.</summary>
    public const int MaximumRecords = 5_000;

    private sealed class EntityView
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Type { get; init; }
        public required string CanonicalKey { get; init; }
        public HashSet<string> Aliases { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Memories { get; } = new(StringComparer.Ordinal);
        public double Confidence { get; set; }
    }

    /// <inheritdoc />
    public async Task<MemoryGraphView> GetGraphAsync(
        string tenantId, string userId, MemoryGraphFilter filter, MemoryGraphLimits limits, CancellationToken cancellationToken)
    {
        var maxNodes = Math.Clamp(limits.MaxNodes, 1, MemoryGraphLimits.AbsoluteMaxNodes);
        var maxEdges = Math.Clamp(limits.MaxEdges, 1, MemoryGraphLimits.AbsoluteMaxEdges);
        var records = await source.LoadUserAsync(tenantId, userId, MaximumRecords, cancellationToken);
        var matching = records.Where(record => MatchesMemory(record, filter)).ToList();

        var entities = BuildEntities(matching, filter);
        var relations = BuildRelations(matching, filter, entities);
        var totals = new MemoryGraphTotals
        {
            Memories = records.Count,
            Entities = entities.Count,
            Relations = relations.Count,
            MemoriesExtracted = records.Count(record => record.Node.ExtractionState is "done" or "empty")
        };

        var ranked = entities.Values
            .OrderByDescending(entity => entity.Memories.Count)
            .ThenByDescending(entity => entity.Confidence)
            .ThenBy(entity => entity.Id, StringComparer.Ordinal)
            .ToList();
        // A full read means older memories may exist that the view does not cover.
        var truncated = ranked.Count > maxNodes - 1 || records.Count >= MaximumRecords;
        var kept = ranked.Take(Math.Max(0, maxNodes - 1)).ToList();
        var keptIds = kept.Select(entity => entity.Id).ToHashSet(StringComparer.Ordinal);

        var edges = relations.Values
            .Where(edge => (edge.Source == MemoryGraphVocabulary.UserSubject || keptIds.Contains(edge.Source)) && keptIds.Contains(edge.Target))
            .OrderByDescending(edge => edge.EvidenceCount)
            .ThenBy(edge => edge.Id, StringComparer.Ordinal)
            .ToList();
        if (edges.Count > maxEdges)
        {
            truncated = true;
            edges = edges.Take(maxEdges).ToList();
        }

        var degree = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var edge in relations.Values)
        {
            degree[edge.Source] = degree.GetValueOrDefault(edge.Source) + 1;
            degree[edge.Target] = degree.GetValueOrDefault(edge.Target) + 1;
        }

        var shown = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            shown[edge.Source] = shown.GetValueOrDefault(edge.Source) + 1;
            shown[edge.Target] = shown.GetValueOrDefault(edge.Target) + 1;
        }

        var nodes = new List<MemoryGraphNode>();
        if (edges.Any(edge => edge.Source == MemoryGraphVocabulary.UserSubject))
        {
            nodes.Add(new MemoryGraphNode(MemoryGraphVocabulary.UserSubject, "user", "You"));
        }

        nodes.AddRange(kept.Select(entity => new MemoryGraphNode(entity.Id, "entity", entity.Name)
        {
            Type = entity.Type,
            Mentions = entity.Memories.Count,
            MemoryCount = entity.Memories.Count,
            Confidence = Math.Round(entity.Confidence, 3),
            Aliases = entity.Aliases.Count == 0 ? null : entity.Aliases.Order(StringComparer.Ordinal).ToList(),
            Expandable = degree.GetValueOrDefault(entity.Id) > shown.GetValueOrDefault(entity.Id)
        }));

        // Possible-same-entity hints between the shown entities: dotted, never counted as relations.
        var hints = new List<MemoryGraphEdge>();
        for (var i = 0; i < kept.Count; i++)
        {
            for (var j = i + 1; j < kept.Count; j++)
            {
                if (EntityResolver.PossiblySameScore(kept[i].CanonicalKey, kept[j].CanonicalKey) is { } score)
                {
                    var (a, b) = string.CompareOrdinal(kept[i].Id, kept[j].Id) <= 0 ? (kept[i], kept[j]) : (kept[j], kept[i]);
                    hints.Add(new MemoryGraphEdge($"hint_{a.Id}_{b.Id}", a.Id, b.Id, "possibly_same")
                    {
                        Hint = true,
                        Confidence = Math.Round(score, 3)
                    });
                }
            }
        }

        var version = matching.Select(record => record.Version).Distinct().Order(StringComparer.Ordinal).LastOrDefault();
        return new MemoryGraphView(nodes, edges.Concat(hints).ToList(), totals, truncated, version);
    }

    /// <inheritdoc />
    public async Task<MemoryGraphNodeDetail?> GetNodeAsync(
        string tenantId, string userId, string nodeId, int neighbourLimit, int evidenceLimit, CancellationToken cancellationToken)
    {
        var records = await source.LoadUserAsync(tenantId, userId, MaximumRecords, cancellationToken);
        var entities = BuildEntities(records, new MemoryGraphFilter());
        if (!entities.TryGetValue(nodeId, out var entity))
        {
            return null;
        }

        var relations = BuildRelations(records, new MemoryGraphFilter(), entities);
        var neighbours = new List<MemoryGraphNeighbour>();
        foreach (var edge in relations.Values)
        {
            var outgoing = edge.Source == nodeId;
            if (!outgoing && edge.Target != nodeId)
            {
                continue;
            }

            var otherId = outgoing ? edge.Target : edge.Source;
            var other = otherId == MemoryGraphVocabulary.UserSubject
                ? new MemoryGraphNode(MemoryGraphVocabulary.UserSubject, "user", "You")
                : entities.TryGetValue(otherId, out var otherEntity)
                    ? new MemoryGraphNode(otherEntity.Id, "entity", otherEntity.Name) { Type = otherEntity.Type }
                    : null;
            if (other is not null)
            {
                neighbours.Add(new MemoryGraphNeighbour(
                    other, edge.Type ?? string.Empty, outgoing ? "out" : "in", edge.EvidenceCount ?? 0, edge.Polarity ?? "affirmed"));
            }
        }

        var evidence = new List<MemoryGraphEvidenceItem>();
        foreach (var record in records.OrderByDescending(record => record.Node.CreatedAt))
        {
            foreach (var mention in record.Entities.Where(item => item.Id == nodeId))
            {
                evidence.Add(new MemoryGraphEvidenceItem(
                    record.Node.Id, record.Node.CreatedAt, record.Node.Category, mention.Evidence.Quote, mention.Evidence.Start,
                    mention.Evidence.End, mention.Confidence, mention.Evidence.Grounding.ToString().ToLowerInvariant(), null, null, null, null));
            }

            foreach (var relation in record.Relations.Where(item => item.SourceId == nodeId || item.TargetId == nodeId))
            {
                evidence.Add(new MemoryGraphEvidenceItem(
                    record.Node.Id, record.Node.CreatedAt, record.Node.Category, relation.Evidence.Quote, relation.Evidence.Start,
                    relation.Evidence.End, relation.Confidence, relation.Evidence.Grounding.ToString().ToLowerInvariant(), relation.Type,
                    LabelOf(relation.SourceId, entities), relation.Polarity.ToString().ToLowerInvariant(), relation.Verified));
            }
        }

        var node = new MemoryGraphNode(entity.Id, "entity", entity.Name)
        {
            Type = entity.Type,
            Mentions = entity.Memories.Count,
            MemoryCount = entity.Memories.Count,
            Confidence = Math.Round(entity.Confidence, 3),
            Aliases = entity.Aliases.Count == 0 ? null : entity.Aliases.Order(StringComparer.Ordinal).ToList()
        };
        var orderedNeighbours = neighbours
            .OrderByDescending(item => item.EvidenceCount)
            .ThenBy(item => item.Node.Label, StringComparer.Ordinal)
            .ToList();
        return new MemoryGraphNodeDetail(
            node,
            orderedNeighbours.Take(Math.Max(0, neighbourLimit)).ToList(),
            orderedNeighbours.Count,
            evidence.Take(Math.Max(0, evidenceLimit)).ToList(),
            evidence.Count);
    }

    /// <inheritdoc />
    public async Task<MemoryGraphMemoryDetail?> GetMemoryAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        var record = await source.LoadMemoryAsync(tenantId, userId, memoryId, cancellationToken);
        return record is null ? null : ToDetail(record);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryGraphMemoryDetail>> ExportUserAsync(
        string tenantId, string userId, int limit, CancellationToken cancellationToken)
    {
        // Over the limit the newest memories are kept, the same ones the memory list of an export holds; they are returned oldest first.
        IReadOnlyList<MemoryGraphMemoryDetail> details = (await source.LoadUserAsync(tenantId, userId, MaximumRecords, cancellationToken))
            .OrderByDescending(record => record.Node.CreatedAt).ThenByDescending(record => record.Node.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, limit)).Reverse().Select(ToDetail).ToList();
        return details;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryGraphUserCount>> ListUsersAsync(
        string tenantId, string? query, int limit, int offset, CancellationToken cancellationToken)
        => source.ListUsersAsync(tenantId, query, limit, offset, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryGraphRecallHit>> FindRelatedMemoriesAsync(
        string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
    {
        var folded = TextFolding.Fold(query);
        if (folded.Length == 0)
        {
            return [];
        }

        // Only the memories around the entities the query names are read, not the user's whole graph.
        var named = (await source.ListEntityNamesAsync(tenantId, userId, MaximumRecords, cancellationToken))
            .Where(entity => entity.Names.Any(name => TextFolding.ContainsFolded(folded, TextFolding.Fold(name))))
            .Select(entity => entity.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (named.Count == 0)
        {
            return [];
        }

        var direct = await source.LoadByEntitiesAsync(tenantId, userId, named, MaximumRecords, cancellationToken);
        var neighbourIds = direct
            .SelectMany(record => record.Relations)
            .SelectMany(relation => named.Contains(relation.SourceId) ? [relation.TargetId]
                : named.Contains(relation.TargetId) ? new[] { relation.SourceId } : [])
            .Where(id => id != MemoryGraphVocabulary.UserSubject && !named.Contains(id))
            .ToHashSet(StringComparer.Ordinal);
        var records = neighbourIds.Count == 0
            ? direct
            : direct.Concat(await source.LoadByEntitiesAsync(tenantId, userId, neighbourIds, MaximumRecords, cancellationToken))
                .DistinctBy(record => record.Node.Id, StringComparer.Ordinal)
                .ToList();

        var entities = BuildEntities(records, new MemoryGraphFilter());
        var matched = entities.Values.Where(entity => named.Contains(entity.Id)).ToList();
        var hits = new Dictionary<string, (double Score, HashSet<string> Names, bool ViaRelation)>(StringComparer.Ordinal);
        foreach (var entity in matched)
        {
            foreach (var memoryId in entity.Memories)
            {
                Add(hits, memoryId, 1.0, entity.Name, viaRelation: false);
            }
        }

        var matchedIds = matched.Select(entity => entity.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var record in records)
        {
            foreach (var relation in record.Relations)
            {
                var other = matchedIds.Contains(relation.SourceId) ? relation.TargetId
                    : matchedIds.Contains(relation.TargetId) ? relation.SourceId : null;
                if (other is null || other == MemoryGraphVocabulary.UserSubject || matchedIds.Contains(other))
                {
                    continue;
                }

                foreach (var neighbourMemory in entities.GetValueOrDefault(other)?.Memories ?? [])
                {
                    Add(hits, neighbourMemory, 0.6, entities[matchedIds.Contains(relation.SourceId) ? relation.SourceId : relation.TargetId].Name, viaRelation: true);
                }
            }
        }

        IReadOnlyList<MemoryGraphRecallHit> result = hits
            .Select(pair => new MemoryGraphRecallHit(pair.Key, pair.Value.Score, pair.Value.Names.Order(StringComparer.Ordinal).ToList(), pair.Value.ViaRelation))
            .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.MemoryId, StringComparer.Ordinal)
            .Take(Math.Max(0, limit)).ToList();
        return result;

        static void Add(Dictionary<string, (double Score, HashSet<string> Names, bool ViaRelation)> map, string memoryId, double score, string name, bool viaRelation)
        {
            if (!map.TryGetValue(memoryId, out var current))
            {
                current = (0, new HashSet<string>(StringComparer.Ordinal), viaRelation);
            }

            current.Names.Add(name);
            map[memoryId] = (Math.Max(current.Score, score), current.Names, current.ViaRelation && viaRelation);
        }
    }

    private static bool MatchesMemory(MemoryGraphRecord record, MemoryGraphFilter filter)
    {
        var node = record.Node;
        if (filter.AgentId is not null && !string.Equals(node.AgentId, filter.AgentId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filter.Category is not null && !string.Equals(node.Category, filter.Category, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filter.Tags.Count > 0 && !filter.Tags.Any(tag => node.Tags.Contains(tag, StringComparer.Ordinal)))
        {
            return false;
        }

        if ((filter.From is { } from && node.CreatedAt < from) || (filter.To is { } to && node.CreatedAt > to))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = TextFolding.Fold(filter.Text);
            var haystack = TextFolding.Fold(node.Excerpt + " " + string.Join(" ", record.Entities.Select(entity => entity.Name)));
            if (!TextFolding.ContainsFolded(haystack, text) && !haystack.Contains(text, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, EntityView> BuildEntities(IEnumerable<MemoryGraphRecord> records, MemoryGraphFilter filter)
    {
        var entities = new Dictionary<string, EntityView>(StringComparer.Ordinal);
        foreach (var record in records.OrderBy(record => record.Node.CreatedAt).ThenBy(record => record.Node.Id, StringComparer.Ordinal))
        {
            foreach (var mention in record.Entities)
            {
                if (filter.EntityType is not null && !string.Equals(mention.Type, filter.EntityType, StringComparison.Ordinal))
                {
                    continue;
                }

                if (filter.MinConfidence is { } min && mention.Confidence < min)
                {
                    continue;
                }

                if (!entities.TryGetValue(mention.Id, out var view))
                {
                    view = new EntityView { Id = mention.Id, Name = mention.Name, Type = mention.Type, CanonicalKey = mention.CanonicalKey };
                    entities[mention.Id] = view;
                }

                foreach (var alias in mention.Aliases)
                {
                    view.Aliases.Add(alias);
                }

                view.Memories.Add(record.Node.Id);
                view.Confidence = Math.Max(view.Confidence, mention.Confidence);
            }
        }

        return entities;
    }

    private static Dictionary<string, MemoryGraphEdge> BuildRelations(
        IEnumerable<MemoryGraphRecord> records, MemoryGraphFilter filter, Dictionary<string, EntityView> entities)
    {
        var groups = new Dictionary<string, List<ExtractedRelation>>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            foreach (var relation in record.Relations)
            {
                if ((filter.RelationTypes.Count > 0 && !filter.RelationTypes.Contains(relation.Type, StringComparer.Ordinal))
                    || (filter.MinConfidence is { } min && relation.Confidence < min)
                    || (filter.VerifiedOnly && !relation.Verified)
                    || (relation.SourceId != MemoryGraphVocabulary.UserSubject && !entities.ContainsKey(relation.SourceId))
                    || !entities.ContainsKey(relation.TargetId))
                {
                    continue;
                }

                var key = AggregateKey(relation);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }

                list.Add(relation);
            }
        }

        // The edge key includes the polarity: an affirmed and a negated relation of the same pair are two edges, never merged.
        return groups.ToDictionary(
            pair => pair.Key,
            pair =>
            {
                var first = pair.Value[0];
                return new MemoryGraphEdge(
                    EntityResolver.RelationId("agg", first.SourceId, first.Type, first.TargetId, first.Polarity),
                    first.SourceId,
                    first.TargetId,
                    "relation")
                {
                    Type = first.Type,
                    EvidenceCount = pair.Value.Count,
                    Confidence = Math.Round(pair.Value.Max(item => item.Confidence), 3),
                    Verified = pair.Value.Any(item => item.Verified),
                    Polarity = first.Polarity.ToString().ToLowerInvariant()
                };
            },
            StringComparer.Ordinal);
    }

    private static string AggregateKey(ExtractedRelation relation)
        => $"{relation.SourceId}\u001f{relation.Type}\u001f{relation.TargetId}\u001f{relation.Polarity}";

    private static string LabelOf(string id, Dictionary<string, EntityView> entities)
        => id == MemoryGraphVocabulary.UserSubject ? "user" : entities.TryGetValue(id, out var entity) ? entity.Name : id;

    private static MemoryGraphMemoryDetail ToDetail(MemoryGraphRecord record)
    {
        var names = record.Entities.ToDictionary(entity => entity.Id, entity => entity.Name, StringComparer.Ordinal);
        string Label(string id) => id == MemoryGraphVocabulary.UserSubject ? "user" : names.GetValueOrDefault(id, id);
        return new MemoryGraphMemoryDetail(
            record.Node.Id,
            record.Node.ExtractionState,
            record.Version,
            record.ExtractedAt,
            record.Entities.Select(entity => new MemoryGraphMemoryEntity(
                entity.Id, entity.Name, entity.Type, entity.Evidence.Quote, entity.Evidence.Start, entity.Evidence.End,
                entity.Confidence, entity.Evidence.Grounding.ToString().ToLowerInvariant())).ToList(),
            record.Relations.Select(relation => new MemoryGraphMemoryRelation(
                relation.Id, relation.Type, relation.SourceId, Label(relation.SourceId), relation.TargetId, Label(relation.TargetId),
                relation.Evidence.Quote, relation.Evidence.Start, relation.Evidence.End, relation.Confidence, relation.Verified,
                relation.Polarity.ToString().ToLowerInvariant())).ToList());
    }
}
