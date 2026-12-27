using System.Diagnostics;
using System.Text.RegularExpressions;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// The Neo4j card of the Storage and health view. The tenant part is the explorer's summary for the tenant (entities, relationships,
/// documents, chunks and the entity types), read through the graph store the tenant resolves; the host part is the install-wide node and
/// relationship counts and the count per label, which the count store answers in constant time. The size on disk is not reported (it
/// depends on the edition and the version). A failing call is not caught here: the status service turns it into an <c>unavailable</c> card.
/// </summary>
public sealed partial class Neo4jStorageStatisticsSource : IStorageStatisticsSource
{
    internal const int MaxLabels = 25;
    internal const string SizeNote = "Store size on disk is not reported: Neo4j does not offer it over the database connection.";

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly IDriver _driver;
    private readonly IGraphStoreResolver? _graphStores;

    /// <summary>Creates the source over the host-default driver.</summary>
    /// <param name="driver">Host-default driver, used for the install-wide counts.</param>
    /// <param name="graphStores">Resolves the graph store of a tenant for the tenant counts; when <see langword="null"/> the tenant part is left out.</param>
    public Neo4jStorageStatisticsSource(IDriver driver, IGraphStoreResolver? graphStores = null)
    {
        _driver = driver;
        _graphStores = graphStores;
    }

    /// <inheritdoc/>
    /// <remarks>Always <c>neo4j</c>.</remarks>
    public string Key => "neo4j";

    /// <inheritdoc/>
    /// <remarks>Always <c>Neo4j</c>.</remarks>
    public string DisplayName => "Neo4j";

    /// <inheritdoc/>
    /// <remarks>The tenant metrics come from the explorer summary of the graph store resolved for the capability <c>retrieval</c> (omitted when no resolver is given or that store is not an <see cref="IGraphExplorer"/>); the host metrics are read through the host-default driver in one read transaction with a 5 second timeout.</remarks>
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var totals = new List<StorageMetric>();
        var tables = new List<StorageTable>();

        var summary = context.IncludeTenant ? await TenantSummaryAsync(context.TenantId, cancellationToken) : null;
        if (summary is not null)
        {
            totals.Add(new StorageMetric("entities", "Entities", summary.Entities, StorageUnit.Count, StatusScope.Tenant));
            totals.Add(new StorageMetric("relationships", "Relationships", summary.Relationships, StorageUnit.Count, StatusScope.Tenant));
            totals.Add(new StorageMetric("documents", "Documents", summary.Documents, StorageUnit.Count, StatusScope.Tenant));
            totals.Add(new StorageMetric("chunks", "Chunks", summary.Chunks, StorageUnit.Count, StatusScope.Tenant));
            tables.Add(new StorageTable(
                "entityTypes", "Entity types",
                [new StorageColumn("type", "Type", null), new StorageColumn("entities", "Entities", StorageUnit.Count)],
                summary.EntityTypes
                    .Select(type => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["type"] = string.IsNullOrEmpty(type.Type) ? "(none)" : type.Type,
                        ["entities"] = (long)type.Count
                    })
                    .ToArray(),
                Truncated: false, StatusScope.Tenant));
        }

        string? note = null;
        if (context.IncludeHost)
        {
            var (hostTotals, labels) = await HostCountsAsync(cancellationToken);
            totals.AddRange(hostTotals);
            tables.Add(labels);
            note = SizeNote;
        }

        return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, totals, null, tables, note, clock.ElapsedMilliseconds);
    }

    private async Task<GraphSummary?> TenantSummaryAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_graphStores is null)
        {
            return null;
        }

        var handle = await _graphStores.ResolveAsync(tenantId, "retrieval", cancellationToken);
        return handle.DocumentStore is IGraphExplorer explorer
            ? await explorer.GetSummaryAsync(tenantId, cancellationToken)
            : null;
    }

    private async Task<(IReadOnlyList<StorageMetric> Totals, StorageTable Labels)> HostCountsAsync(CancellationToken cancellationToken)
    {
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            async Task<long> CountAsync(string cypher)
            {
                var cursor = await tx.RunAsync(cypher);
                return (await cursor.SingleAsync())["n"].As<long>();
            }

            var nodes = await CountAsync("MATCH (n) RETURN count(n) AS n");
            var relationships = await CountAsync("MATCH ()-[r]->() RETURN count(r) AS n");

            var labelCursor = await tx.RunAsync("CALL db.labels() YIELD label RETURN label ORDER BY label");
            var names = new List<string>();
            await foreach (var record in labelCursor)
            {
                names.Add(record["label"].As<string>());
            }

            // A label comes from the database, not from a caller, and is still written into the statement, so only plain identifiers are.
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            foreach (var label in names.Where(name => PlainLabel().IsMatch(name)).Take(MaxLabels))
            {
                rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["label"] = label,
                    ["nodes"] = await CountAsync($"MATCH (n:`{label}`) RETURN count(n) AS n")
                });
            }

            IReadOnlyList<StorageMetric> totals =
            [
                new StorageMetric("nodes", "Nodes (install-wide)", nodes, StorageUnit.Count, StatusScope.Host),
                new StorageMetric("allRelationships", "Relationships (install-wide)", relationships, StorageUnit.Count, StatusScope.Host)
            ];
            var table = new StorageTable(
                "labels", "Nodes per label",
                [new StorageColumn("label", "Label", null), new StorageColumn("nodes", "Nodes", StorageUnit.Count)],
                rows, Truncated: names.Count > MaxLabels, StatusScope.Host);
            return (totals, table);
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex PlainLabel();
}
