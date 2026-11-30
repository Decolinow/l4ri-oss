
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Extensions.Web.MemoryGraph;

/// <summary>The query string of a graph request, shared by the admin and the self route.</summary>
public sealed class MemoryGraphQuery
{
    /// <summary><c>map</c> (default, read from the audit store) or <c>entities</c> (the extracted graph).</summary>
    public string? Mode { get; set; }

    /// <summary>The user whose graph to read; another user than the caller needs <c>lari.memories.read_all</c> (checked by the controller). The reader itself takes the user as a parameter and does not read this field.</summary>
    public string? UserId { get; set; }
    /// <summary>Only memories written by this agent.</summary>
    public Guid? AgentId { get; set; }
    /// <summary>Only memories of this category (trimmed; blank means no filter).</summary>
    public string? Category { get; set; }

    /// <summary>Comma separated tags (map and entities mode).</summary>
    public string? Tags { get; set; }

    /// <summary>Only entities of this type (entities mode; ignored in map mode).</summary>
    public string? EntityType { get; set; }

    /// <summary>Comma separated relation types (entities mode).</summary>
    public string? RelationTypes { get; set; }

    /// <summary>Start of the period filter; must be before <see cref="To"/> when both are set.</summary>
    public DateTimeOffset? From { get; set; }
    /// <summary>End of the period filter.</summary>
    public DateTimeOffset? To { get; set; }
    /// <summary>Lowest extraction confidence, 0 to 1 (entities mode; ignored in map mode).</summary>
    public double? MinConfidence { get; set; }
    /// <summary>Only verified entities and relations (entities mode; ignored in map mode).</summary>
    public bool VerifiedOnly { get; set; }
    /// <summary>Free text filter, at most 100 characters.</summary>
    public string? Q { get; set; }
    /// <summary>Most nodes returned, 1 to <c>MemoryGraphLimits.AbsoluteMaxNodes</c>; default 150.</summary>
    public int? MaxNodes { get; set; }
    /// <summary>Most edges returned, 1 to <c>MemoryGraphLimits.AbsoluteMaxEdges</c>; default 450.</summary>
    public int? MaxEdges { get; set; }
}

/// <summary>A refused graph request: the HTTP status to answer with and a machine code with a message.</summary>
/// <param name="Status">The HTTP status (400 for an invalid parameter, 404 when no memory audit store is configured, 409 when the entities view has no graph store).</param>
/// <param name="Code">Machine code, for example <c>invalid_mode</c>, <c>invalid_limit</c>, <c>invalid_period</c>, <c>invalid_text</c>, <c>invalid_confidence</c>, <c>memory_unavailable</c> or <c>graph_store_unavailable</c>.</param>
/// <param name="Message">Human readable explanation.</param>
public sealed record MemoryGraphReadError(int Status, string Code, string Message);

/// <summary>The outcome of reading a graph: the view, or the error that refused the request.</summary>
/// <param name="Mode">The mode that was served: <c>map</c> or <c>entities</c>.</param>
/// <param name="View">The graph, or null when <paramref name="Error"/> is set.</param>
/// <param name="Error">Why the request was refused, or null on success.</param>
/// <param name="FilterCount">How many filters the request set (for the audit entry).</param>
/// <param name="FilterNames">The names, never the values, of the filters the request set.</param>
public sealed record MemoryGraphReadResult(string Mode, MemoryGraphView? View, MemoryGraphReadError? Error, int FilterCount, IReadOnlyList<string> FilterNames);

/// <summary>Validates a graph request and reads the map or the entities graph of one user. The tenant and the user come from the caller, never from the query.</summary>
public sealed class MemoryGraphReader(IMemoryAuditStore? audit, IMemoryGraphStoreResolver? stores)
{
    /// <summary>Nodes returned when the request sets no <c>maxNodes</c>.</summary>
    public const int DefaultMaxNodes = 150;
    /// <summary>Edges returned when the request sets no <c>maxEdges</c>.</summary>
    public const int DefaultMaxEdges = 450;
    /// <summary>Longest search text, in characters.</summary>
    public const int MaximumTextLength = 100;

    /// <summary>
    /// Validates <paramref name="query"/> and reads the graph. A <c>map</c> request (the default) is built from the live memory writes of the
    /// audit store and needs no graph store; an <c>entities</c> request reads the extracted graph from the tenant's active graph store. A
    /// refused request comes back as <see cref="MemoryGraphReadResult.Error"/>, not as an exception.
    /// </summary>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="userId">The user whose graph is read; taken from the caller, never from the query.</param>
    /// <param name="query">The request parameters.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The result described above.</returns>
    public async Task<MemoryGraphReadResult> ReadAsync(
        string tenantId, string userId, MemoryGraphQuery query, CancellationToken cancellationToken)
    {
        var mode = string.IsNullOrWhiteSpace(query.Mode) ? "map" : query.Mode.Trim().ToLowerInvariant();
        if (mode is not ("map" or "entities"))
        {
            return Fail(mode, 400, "invalid_mode", "mode must be map or entities.");
        }

        if (query.MaxNodes is < 1 or > MemoryGraphLimits.AbsoluteMaxNodes
            || query.MaxEdges is < 1 or > MemoryGraphLimits.AbsoluteMaxEdges)
        {
            return Fail(mode, 400, "invalid_limit",
                $"maxNodes must be between 1 and {MemoryGraphLimits.AbsoluteMaxNodes} and maxEdges between 1 and {MemoryGraphLimits.AbsoluteMaxEdges}.");
        }

        if (query.From is { } from && query.To is { } to && from >= to)
        {
            return Fail(mode, 400, "invalid_period", "The start of the period must be before its end.");
        }

        if (query.Q is { Length: > MaximumTextLength })
        {
            return Fail(mode, 400, "invalid_text", $"The search text must be at most {MaximumTextLength} characters.");
        }

        if (query.MinConfidence is < 0 or > 1)
        {
            return Fail(mode, 400, "invalid_confidence", "minConfidence must be between 0 and 1.");
        }

        var tags = Split(query.Tags);
        var relationTypes = Split(query.RelationTypes);
        var names = FilterNames(query);
        var limits = new MemoryGraphLimits(query.MaxNodes ?? DefaultMaxNodes, query.MaxEdges ?? DefaultMaxEdges);

        if (mode == "map")
        {
            if (audit is null)
            {
                return Fail(mode, 404, "memory_unavailable", "No memory audit store is configured.");
            }

            var page = await audit.QueryLiveWritesAsync(
                tenantId,
                new MemoryMapQuery(
                    userId,
                    query.AgentId,
                    string.IsNullOrWhiteSpace(query.Category) ? null : query.Category.Trim(),
                    tags.Count == 0 ? null : tags,
                    string.IsNullOrWhiteSpace(query.Q) ? null : query.Q.Trim(),
                    query.From,
                    query.To,
                    Math.Min(limits.MaxNodes, MemoryMapQuery.MaximumLimit)),
                cancellationToken);
            return new MemoryGraphReadResult(mode, MemoryMapGraphBuilder.Build(userId, page, limits.MaxNodes, limits.MaxEdges), null, names.Count, names);
        }

        var handle = stores is null ? null : await stores.ResolveAsync(tenantId, cancellationToken);
        if (handle is null)
        {
            return Fail(mode, 409, "graph_store_unavailable", "No graph storage module is active, so the entities view is not available. The memory map still is.");
        }

        var filter = new MemoryGraphFilter
        {
            AgentId = query.AgentId?.ToString(),
            Category = string.IsNullOrWhiteSpace(query.Category) ? null : query.Category.Trim(),
            Tags = tags,
            EntityType = string.IsNullOrWhiteSpace(query.EntityType) ? null : query.EntityType.Trim(),
            RelationTypes = relationTypes,
            From = query.From,
            To = query.To,
            MinConfidence = query.MinConfidence,
            VerifiedOnly = query.VerifiedOnly,
            Text = string.IsNullOrWhiteSpace(query.Q) ? null : query.Q.Trim()
        };
        var view = await handle.Explorer.GetGraphAsync(tenantId, userId, filter, limits, cancellationToken);
        return new MemoryGraphReadResult(mode, view, null, names.Count, names);
    }

    private static MemoryGraphReadResult Fail(string mode, int status, string code, string message)
        => new(mode, null, new MemoryGraphReadError(status, code, message), 0, []);

    private static List<string> Split(string? csv)
        => string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).Take(MemoryTags.MaximumCount * 4).ToList();

    /// <summary>The names (never the values) of the filters a request set, for the audit entry.</summary>
    private static List<string> FilterNames(MemoryGraphQuery query)
    {
        var names = new List<string>();
        if (query.AgentId is not null) names.Add("agentId");
        if (!string.IsNullOrWhiteSpace(query.Category)) names.Add("category");
        if (!string.IsNullOrWhiteSpace(query.Tags)) names.Add("tags");
        if (!string.IsNullOrWhiteSpace(query.EntityType)) names.Add("entityType");
        if (!string.IsNullOrWhiteSpace(query.RelationTypes)) names.Add("relationTypes");
        if (query.From is not null) names.Add("from");
        if (query.To is not null) names.Add("to");
        if (query.MinConfidence is not null) names.Add("minConfidence");
        if (query.VerifiedOnly) names.Add("verifiedOnly");
        if (!string.IsNullOrWhiteSpace(query.Q)) names.Add("q");
        return names;
    }
}
