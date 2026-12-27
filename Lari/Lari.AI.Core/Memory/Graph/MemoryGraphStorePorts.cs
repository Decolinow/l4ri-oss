namespace Lari.AI.Core.Memory.Graph;

/// <summary>The memory node written with its derived graph: the facts the graph keeps about one memory (never its full content).</summary>
/// <param name="Id">The memory id.</param>
/// <param name="Category">The category the memory was saved with.</param>
/// <param name="Importance">Importance, 1 to 5.</param>
/// <param name="CreatedAt">When the memory was saved.</param>
/// <param name="AgentId">The agent that saved it, when known.</param>
/// <param name="AgentName">The agent name at save time, kept so the label survives a deleted agent.</param>
/// <param name="SessionId">The session it was saved in.</param>
/// <param name="RunId">The run that saved it.</param>
/// <param name="Tags">The normalized tags of the memory.</param>
/// <param name="Excerpt">A short excerpt of the text, for display in the graph.</param>
/// <param name="ContentHash">Hash of the text, used to see whether a memory changed since its graph was derived.</param>
/// <param name="ExtractionState">The extraction state of the memory, for example pending, extracted or failed.</param>
public sealed record MemoryGraphMemoryNode(
    string Id,
    string Category,
    int Importance,
    DateTimeOffset CreatedAt,
    string? AgentId,
    string? AgentName,
    string? SessionId,
    string? RunId,
    IReadOnlyList<string> Tags,
    string Excerpt,
    string ContentHash,
    string ExtractionState);

/// <summary>One memory's derived graph, written in one replace: the previous derived edges of the memory are removed first.</summary>
/// <param name="TenantId">The tenant that owns the graph.</param>
/// <param name="UserId">The user that owns the graph.</param>
/// <param name="Memory">The memory node.</param>
/// <param name="Entities">The entities mentioned in the memory.</param>
/// <param name="Relations">The relations between those entities.</param>
/// <param name="ExtractorVersion">The extractor version that produced them (<see cref="IMemoryGraphExtractor.Version"/>).</param>
/// <param name="ExtractedAt">When the extraction ran.</param>
public sealed record MemoryGraphWrite(
    string TenantId,
    string UserId,
    MemoryGraphMemoryNode Memory,
    IReadOnlyList<ExtractedEntity> Entities,
    IReadOnlyList<ExtractedRelation> Relations,
    string ExtractorVersion,
    DateTimeOffset ExtractedAt);

/// <summary>Write side of the per-user memory graph.</summary>
public interface IMemoryGraphStore
{
    /// <summary>Replaces the memory node and its derived edges in one transaction; entities left with no mention are removed. Idempotent.</summary>
    Task ReplaceMemoryGraphAsync(MemoryGraphWrite write, CancellationToken cancellationToken);

    /// <summary>Removes the memory node, its mention and relation edges and any entity left without a mention. Returns the number of memory nodes removed.</summary>
    Task<int> DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken);

    /// <summary>Removes everything of one user. Returns the number of nodes removed.</summary>
    Task<int> DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken);

    /// <summary>Removes everything of a tenant (tenant deletion).</summary>
    Task<int> DeleteTenantAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Pages the memory ids the graph holds for a user (ordinal order, <paramref name="after"/> exclusive) for reconciliation.</summary>
    Task<IReadOnlyList<string>> ListMemoryIdsAsync(
        string tenantId, string userId, int limit, string? after, CancellationToken cancellationToken);

    /// <summary>The users that have a graph in the tenant (page of ids, ordinal order, <paramref name="after"/> exclusive).</summary>
    Task<IReadOnlyList<string>> ListUserIdsAsync(string tenantId, int limit, string? after, CancellationToken cancellationToken);
}

/// <summary>Narrows what the graph view draws. Unset members do not filter.</summary>
public sealed record MemoryGraphFilter
{
    /// <summary>Only memories saved by this agent.</summary>
    public string? AgentId { get; init; }

    /// <summary>Only memories of this category.</summary>
    public string? Category { get; init; }

    /// <summary>Only memories carrying these tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Only entities of this type.</summary>
    public string? EntityType { get; init; }

    /// <summary>Only relations of these types.</summary>
    public IReadOnlyList<string> RelationTypes { get; init; } = [];

    /// <summary>Only memories created at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only memories created at or before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Hides entities and relations below this confidence (0 to 1).</summary>
    public double? MinConfidence { get; init; }

    /// <summary>Hides relations that the verification pass did not confirm.</summary>
    public bool VerifiedOnly { get; init; }

    /// <summary>Free text matched against entity names.</summary>
    public string? Text { get; init; }
}

/// <summary>The size bounds of a drawn graph. The view is cut at these counts and flagged <see cref="MemoryGraphView.Truncated"/>.</summary>
/// <param name="MaxNodes">Most nodes to return; capped at <see cref="AbsoluteMaxNodes"/>.</param>
/// <param name="MaxEdges">Most edges to return; capped at <see cref="AbsoluteMaxEdges"/>.</param>
public sealed record MemoryGraphLimits(int MaxNodes, int MaxEdges)
{
    /// <summary>The hard ceiling on nodes of one view, whatever the caller asks.</summary>
    public const int AbsoluteMaxNodes = 300;
    /// <summary>The hard ceiling on edges of one view, whatever the caller asks.</summary>
    public const int AbsoluteMaxEdges = 900;
}

/// <summary>A node of a drawn graph: the user, a memory, an entity, or in the map mode a category, tag, agent or period.</summary>
public sealed record MemoryGraphNode(string Id, string Kind, string Label)
{
    /// <summary>The entity type, for an entity node.</summary>
    public string? Type { get; init; }

    /// <summary>How many memories mention the entity.</summary>
    public int? Mentions { get; init; }

    /// <summary>How many memories the node groups (category, tag, agent and period nodes of the map mode).</summary>
    public int? MemoryCount { get; init; }

    /// <summary>Best confidence of the mentions of the entity, 0 to 1.</summary>
    public double? Confidence { get; init; }

    /// <summary>Other surface forms of the entity.</summary>
    public IReadOnlyList<string>? Aliases { get; init; }

    /// <summary>True when the node has neighbours that this view did not include.</summary>
    public bool? Expandable { get; init; }

    /// <summary>The category, for a memory node.</summary>
    public string? Category { get; init; }

    /// <summary>When the memory was saved, for a memory node.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Importance 1 to 5, for a memory node.</summary>
    public int? Importance { get; init; }

    /// <summary>The extraction state of the memory, for a memory node.</summary>
    public MemoryGraphNodeExtraction? Extraction { get; init; }
}

/// <summary>The extraction state of a memory node: its state and how many entities and relations were derived.</summary>
public sealed record MemoryGraphNodeExtraction(string State, int Entities, int Relations);

/// <summary>An edge of a drawn graph: a mention, a derived relation or a grouping link.</summary>
public sealed record MemoryGraphEdge(string Id, string Source, string Target, string Kind)
{
    /// <summary>The relation type, for a relation edge.</summary>
    public string? Type { get; init; }

    /// <summary>How many memories back the edge.</summary>
    public int? EvidenceCount { get; init; }

    /// <summary>Best confidence among its evidence, 0 to 1.</summary>
    public double? Confidence { get; init; }

    /// <summary>True when the verification pass confirmed the relation.</summary>
    public bool? Verified { get; init; }

    /// <summary><c>affirmed</c> or <c>negated</c>; null for edges that are not relations.</summary>
    public string? Polarity { get; init; }

    /// <summary>True for a <c>MG_POSSIBLY_SAME_AS</c> hint (drawn dotted, never counted).</summary>
    public bool? Hint { get; init; }
}

/// <summary>Counts over the whole graph of the user, not over the (possibly truncated) view.</summary>
public sealed record MemoryGraphTotals
{
    /// <summary>Memory nodes.</summary>
    public int Memories { get; init; }

    /// <summary>Distinct entities.</summary>
    public int Entities { get; init; }

    /// <summary>Distinct relations (hints are not counted).</summary>
    public int Relations { get; init; }

    /// <summary>Memories whose extraction finished.</summary>
    public int MemoriesExtracted { get; init; }

    /// <summary>Memories waiting for extraction.</summary>
    public int MemoriesPending { get; init; }

    /// <summary>Memories whose extraction failed.</summary>
    public int MemoriesFailed { get; init; }
}

/// <summary>A drawn graph.</summary>
/// <param name="Nodes">The nodes, at most the requested limit.</param>
/// <param name="Edges">The edges between the returned nodes.</param>
/// <param name="Totals">Counts over the whole graph of the user.</param>
/// <param name="Truncated">True when the limits cut nodes or edges.</param>
/// <param name="ExtractorVersion">The extractor version of the data, when it is uniform.</param>
public sealed record MemoryGraphView(
    IReadOnlyList<MemoryGraphNode> Nodes,
    IReadOnlyList<MemoryGraphEdge> Edges,
    MemoryGraphTotals Totals,
    bool Truncated,
    string? ExtractorVersion);

/// <summary>A node next to the inspected one: the relation it is reached through, the direction (out or in), how many memories back it and its polarity.</summary>
public sealed record MemoryGraphNeighbour(MemoryGraphNode Node, string Via, string Direction, int EvidenceCount, string Polarity);

/// <summary>One quote that backs a mention or a relation: the memory it is in, the offsets in that memory and how it was grounded.</summary>
public sealed record MemoryGraphEvidenceItem(
    string MemoryId,
    DateTimeOffset CreatedAt,
    string Category,
    string Quote,
    int Start,
    int End,
    double Confidence,
    string Grounding,
    string? RelationType,
    string? RelationSourceLabel,
    string? RelationPolarity,
    bool? Verified);

/// <summary>An entity node with a bounded page of neighbours and evidence; the totals count what exists beyond the page.</summary>
public sealed record MemoryGraphNodeDetail(
    MemoryGraphNode Node,
    IReadOnlyList<MemoryGraphNeighbour> Neighbours,
    int TotalNeighbours,
    IReadOnlyList<MemoryGraphEvidenceItem> Evidence,
    int TotalEvidence);

/// <summary>What the graph holds about one memory: used by the memory detail and the export.</summary>
public sealed record MemoryGraphMemoryDetail(
    string MemoryId,
    string ExtractionState,
    string? ExtractorVersion,
    DateTimeOffset? ExtractedAt,
    IReadOnlyList<MemoryGraphMemoryEntity> Entities,
    IReadOnlyList<MemoryGraphMemoryRelation> Relations);

/// <summary>An entity of one memory with the quote and its character offsets.</summary>
public sealed record MemoryGraphMemoryEntity(
    string Id, string Name, string Type, string Quote, int Start, int End, double Confidence, string Grounding);

/// <summary>A relation of one memory with the quote and its character offsets.</summary>
public sealed record MemoryGraphMemoryRelation(
    string Id, string Type, string Source, string SourceLabel, string Target, string TargetLabel,
    string Quote, int Start, int End, double Confidence, bool Verified, string Polarity);

/// <summary>Size of the graph of one user, for the admin listing.</summary>
public sealed record MemoryGraphUserCount(string UserId, int Memories, int Entities, int Relations);

/// <summary>A memory the recall found through the graph: matched entity names, and how it is linked.</summary>
public sealed record MemoryGraphRecallHit(string MemoryId, double Score, IReadOnlyList<string> Entities, bool ViaRelation);

/// <summary>Read side of the per-user memory graph: typed, bounded, tenant and user on every call.</summary>
public interface IMemoryGraphExplorer
{
    /// <summary>Draws the graph of one user within the filter and limits; the view says when it was truncated.</summary>
    Task<MemoryGraphView> GetGraphAsync(
        string tenantId, string userId, MemoryGraphFilter filter, MemoryGraphLimits limits, CancellationToken cancellationToken);

    /// <summary>One node (an entity) with its neighbours and the evidence of its mentions and relations; null when the node is not the user's.</summary>
    Task<MemoryGraphNodeDetail?> GetNodeAsync(
        string tenantId, string userId, string nodeId, int neighbourLimit, int evidenceLimit, CancellationToken cancellationToken);

    /// <summary>The entities, relations and extraction state the graph holds for one memory; null when it holds none.</summary>
    Task<MemoryGraphMemoryDetail?> GetMemoryAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken);

    /// <summary>The whole derived graph of one user (entities and relations with their quotes), for the export.</summary>
    Task<IReadOnlyList<MemoryGraphMemoryDetail>> ExportUserAsync(
        string tenantId, string userId, int limit, CancellationToken cancellationToken);

    /// <summary>The users of the tenant that have a graph, optionally filtered by a text query, paged by <paramref name="limit"/> and <paramref name="offset"/>.</summary>
    Task<IReadOnlyList<MemoryGraphUserCount>> ListUsersAsync(
        string tenantId, string? query, int limit, int offset, CancellationToken cancellationToken);

    /// <summary>
    /// Finds memories of the user linked to the entities the <paramref name="query"/> names (surface forms matched after folding):
    /// memories that mention such an entity, and memories that mention an entity one relation away from it. Used by the recall.
    /// </summary>
    Task<IReadOnlyList<MemoryGraphRecallHit>> FindRelatedMemoriesAsync(
        string tenantId, string userId, string query, int limit, CancellationToken cancellationToken);
}

/// <summary>The write and read side of the memory graph of a tenant, with the kind of store behind them (for example <c>neo4j</c>).</summary>
public sealed record MemoryGraphStoreHandle(IMemoryGraphStore Store, IMemoryGraphExplorer Explorer, string StoreKind);

/// <summary>Resolves the graph store holding the memory graph of a tenant. A <c>null</c> handle means no graph store is active (the entities mode is unavailable).</summary>
public interface IMemoryGraphStoreResolver
{
    /// <summary>Returns the handle of the active graph store of the tenant, or <see langword="null"/> when none is active.</summary>
    ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken);
}

/// <summary>Removes the graph data of a deleted memory or user. Called by the memory service inside its delete paths.</summary>
public interface IMemoryGraphErasure
{
    /// <summary>Removes the graph data of one memory.</summary>
    Task DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken);

    /// <summary>Removes the whole graph of a user.</summary>
    Task DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken);
}

/// <summary>Finds memories through the graph for the recall (behind <c>Memory:Graph:Recall:Enabled</c>).</summary>
public interface IMemoryGraphRecall
{
    /// <summary>Whether the recall is switched on; when false the memory service does not call it.</summary>
    bool Enabled { get; }

    /// <summary>Weight of a graph link: a returned memory gains <c>Boost * hit score</c>, and an added one starts at half of that.</summary>
    double Boost { get; }

    /// <summary>The most memories the recall adds that the search did not return.</summary>
    int MaxAdded { get; }

    /// <summary>Finds up to <paramref name="limit"/> memories of the user linked to the entities named by the query.</summary>
    Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(
        string tenantId, string userId, string query, int limit, CancellationToken cancellationToken);
}

/// <summary>An entity of one user and the names and aliases it was mentioned by.</summary>
public sealed record MemoryGraphEntityName(string Id, IReadOnlyList<string> Names);

/// <summary>One memory's derived graph as a store holds it: the memory facts and the entities and relations extracted from it.</summary>
public sealed record MemoryGraphRecord(
    MemoryGraphMemoryNode Node,
    string Version,
    DateTimeOffset ExtractedAt,
    IReadOnlyList<ExtractedEntity> Entities,
    IReadOnlyList<ExtractedRelation> Relations);

/// <summary>
/// What a graph store has to offer for reading: the derived graph of one user as records, and the per-user counts. The aggregation,
/// filtering and ranking of the explorer is done once, over these records, for every store.
/// </summary>
public interface IMemoryGraphRecordSource
{
    /// <summary>The newest <paramref name="limit"/> memory records of the user (tenant and user on every call).</summary>
    Task<IReadOnlyList<MemoryGraphRecord>> LoadUserAsync(string tenantId, string userId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The record of one memory of the user, however old it is, or <c>null</c>. The default reads every record of the user;
    /// a store overrides it with a read by id.
    /// </summary>
    async Task<MemoryGraphRecord?> LoadMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
        => (await LoadUserAsync(tenantId, userId, int.MaxValue, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(record => record.Node.Id == memoryId);

    /// <summary>
    /// The entities of the user with every surface form, for matching a query against them. The default derives them from
    /// <see cref="LoadUserAsync"/>; a store overrides it with a read of the entities alone.
    /// </summary>
    async Task<IReadOnlyList<MemoryGraphEntityName>> ListEntityNamesAsync(
        string tenantId, string userId, int limit, CancellationToken cancellationToken)
        => (await LoadUserAsync(tenantId, userId, limit, cancellationToken).ConfigureAwait(false))
            .SelectMany(record => record.Entities)
            .GroupBy(entity => entity.Id, StringComparer.Ordinal)
            .Select(group => new MemoryGraphEntityName(
                group.Key,
                group.SelectMany(entity => entity.Aliases.Prepend(entity.Name)).Distinct(StringComparer.Ordinal).ToList()))
            .ToList();

    /// <summary>
    /// The newest <paramref name="limit"/> memory records of the user that mention one of the entities. The default filters
    /// <see cref="LoadUserAsync"/>; a store overrides it with a query by entity.
    /// </summary>
    async Task<IReadOnlyList<MemoryGraphRecord>> LoadByEntitiesAsync(
        string tenantId, string userId, IReadOnlyCollection<string> entityIds, int limit, CancellationToken cancellationToken)
    {
        var wanted = entityIds.ToHashSet(StringComparer.Ordinal);
        return (await LoadUserAsync(tenantId, userId, limit, cancellationToken).ConfigureAwait(false))
            .Where(record => record.Entities.Any(entity => wanted.Contains(entity.Id)))
            .ToList();
    }

    /// <summary>The users of the tenant with their counts; paging as in <see cref="IMemoryGraphExplorer.ListUsersAsync"/>.</summary>
    Task<IReadOnlyList<MemoryGraphUserCount>> ListUsersAsync(
        string tenantId, string? query, int limit, int offset, CancellationToken cancellationToken);
}

/// <summary>What a graph storage module offers for the memory graph: the write side and the record source, both bound to one tenant-resolved cluster.</summary>
public sealed record MemoryGraphBackend(IMemoryGraphStore Store, IMemoryGraphRecordSource Records, string StoreKind);
