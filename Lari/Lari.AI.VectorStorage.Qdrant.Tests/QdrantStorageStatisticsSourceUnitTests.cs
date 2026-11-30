using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.VectorStorage.Qdrant.Status;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

/// <summary>The mapping of the Qdrant card, with the two client calls behind delegates (no server).</summary>
public sealed class QdrantStorageStatisticsSourceUnitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StorageStatisticsContext Context(bool host = true) => new("default", host, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: !host);

    private static QdrantStorageStatisticsSource Source(IReadOnlyDictionary<string, VectorCollectionInfo?> collections)
        => new(
            _ => Task.FromResult<IReadOnlyList<string>>(collections.Keys.ToArray()),
            (name, _) => Task.FromResult(collections[name]));

    [Fact]
    public async Task OneRowPerCollectionWithPointsAndDimensionsAndNoDiskSize()
    {
        var source = Source(new Dictionary<string, VectorCollectionInfo?>
        {
            ["b"] = new(7, 7, 2, 1536, VectorDistance.Cosine, "green"),
            ["a"] = new(5, 0, 1, 768, VectorDistance.Dot, "green")
        });

        var card = await source.CollectAsync(Context(), Ct);

        var rows = card.Tables.Single().Rows;
        Assert.Equal(["a", "b"], rows.Select(row => (string)row["collection"]!));
        Assert.Equal(5L, rows[0]["points"]);
        Assert.Equal(768, rows[0]["dimensions"]);
        Assert.Equal(12d, card.Totals.Single(metric => metric.Key == "points").Value);
        Assert.Equal(QdrantStorageStatisticsSource.DiskNote, card.Note);
        Assert.All(card.Totals, metric => Assert.Equal(StatusScope.Host, metric.Scope));
    }

    [Fact]
    public async Task ARedCollectionTurnsTheCardRed()
    {
        var source = Source(new Dictionary<string, VectorCollectionInfo?> { ["a"] = new(1, 1, 1, 3, VectorDistance.Cosine, "red") });

        var card = await source.CollectAsync(Context(), Ct);

        Assert.Equal(StatusSeverity.Red, card.Severity);
    }

    [Fact]
    public async Task ACollectionDeletedDuringTheReadIsSkipped()
    {
        var source = Source(new Dictionary<string, VectorCollectionInfo?> { ["gone"] = null, ["a"] = new(1, 1, 1, 3, VectorDistance.Cosine, "green") });

        var card = await source.CollectAsync(Context(), Ct);

        Assert.Equal(["a"], card.Tables.Single().Rows.Select(row => (string)row["collection"]!));
    }

    [Fact]
    public async Task TheTenantPartHoldsNothing()
    {
        var source = Source(new Dictionary<string, VectorCollectionInfo?> { ["a"] = new(1, 1, 1, 3, VectorDistance.Cosine, "green") });

        var card = await source.CollectAsync(Context(host: false), Ct);

        Assert.Empty(card.Totals);
        Assert.Empty(card.Tables);
        Assert.Null(card.Note);
    }
}
