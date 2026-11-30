using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Observability.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Observability;

/// <summary>
/// The store metric labels come from fixed vocabularies. A collection or table the map does not know, whoever created it, is
/// <c>other</c>, and a statement or command outside the vocabulary is <c>other</c>, so no name can add a series.
/// </summary>
public sealed class StoreMetricLabelsTests
{
    [Theory]
    [InlineData("find", "find")]
    [InlineData("insert", "insert")]
    [InlineData("update", "update")]
    [InlineData("delete", "delete")]
    [InlineData("aggregate", "aggregate")]
    [InlineData("count", "count")]
    [InlineData("findAndModify", "findAndModify")]
    [InlineData("findandmodify", "findAndModify")]
    [InlineData("getMore", "getMore")]
    [InlineData("createIndexes", "other")]
    [InlineData("distinct", "other")]
    [InlineData("endSessions", "other")]
    [InlineData("a-command-a-user-invented", "other")]
    [InlineData(null, "other")]
    public void MongoCommand_IsFoldedToTheFixedVocabulary(string? commandName, string expected)
    {
        var label = StoreMetricLabels.MongoCommand(commandName);

        Assert.Equal(expected, label);
        Assert.Contains(label, StoreMetricLabels.MongoCommands);
    }

    [Theory]
    [InlineData("background_actions", "runs")]
    [InlineData("agent_runs", "runs")]
    [InlineData("chat_messages", "conversations")]
    [InlineData("budgets", "billing")]
    [InlineData("lari_usage_rollups", "billing")]
    [InlineData("access_profiles", "identity")]
    [InlineData("tenants", "identity")]
    [InlineData("user_preferences", "identity")]
    [InlineData("lari_user_preferences", "identity")]
    [InlineData("rag_documents", "retrieval")]
    [InlineData("memories", "memory")]
    [InlineData("module_config", "modules")]
    [InlineData("agents", "other")]
    [InlineData("acme-private-notes", "other")]
    [InlineData("", "other")]
    [InlineData(null, "other")]
    public void Group_MapsAKnownCollectionAndFoldsAnyOtherNameToOther(string? name, string expected)
    {
        var group = StoreMetricLabels.Group(name);

        Assert.Equal(expected, group);
        Assert.Contains(group, StoreMetricLabels.Groups);
    }

    [Theory]
    [InlineData("SELECT action_json FROM lari_background_actions WHERE id = @id", "select", "runs")]
    [InlineData("  select 1", "select", "other")]
    [InlineData("INSERT INTO lari_chat_messages (id) VALUES (@id)", "insert", "conversations")]
    [InlineData("UPDATE lari_budgets SET x = 1", "update", "billing")]
    [InlineData("DELETE FROM lari_background_actions WHERE id IN (SELECT id FROM lari_tenants)", "delete", "runs")]
    [InlineData("SELECT requested_at\nFROM lari_background_actions\nORDER BY requested_at LIMIT 1", "select", "runs")]
    [InlineData("CREATE TABLE IF NOT EXISTS lari_runs (id TEXT)", "other", "other")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM lari_tenants", "other", "identity")]
    [InlineData("SELECT * FROM acme_tenant_table", "select", "other")]
    [InlineData("", "other", "other")]
    [InlineData(null, "other", "other")]
    public void SqlStatements_AreLabelledByTheirFirstKeywordAndTheTableGroup(string? sql, string command, string group)
    {
        Assert.Equal(command, StoreMetricLabels.SqlCommand(sql));
        Assert.Equal(group, StoreMetricLabels.SqlGroup(sql));
        Assert.Contains(StoreMetricLabels.SqlCommand(sql), StoreMetricLabels.SqlCommands);
        Assert.Contains(StoreMetricLabels.SqlGroup(sql), StoreMetricLabels.Groups);
    }

    [Fact]
    public void Record_WritesTheDurationWithThreeLabels_AndCountsAnErrorOnlyForAFailedCommand()
    {
        var measurements = new List<(string Instrument, double Value, Dictionary<string, string> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == StoreMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
            lock (measurements) measurements.Add((instrument.Name, value, map));
        }

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();

        StoreMetrics.Record(StoreMetrics.StoreMongoDb, "find", "runs", TimeSpan.FromMilliseconds(250), failed: false);
        StoreMetrics.Record(StoreMetrics.StorePostgreSql, "update", "billing", TimeSpan.FromSeconds(2), failed: true);

        Assert.Equal(2, measurements.Count(m => m.Instrument == "lari.store.duration"));
        var error = Assert.Single(measurements, m => m.Instrument == "lari.store.errors");
        Assert.Equal(["collection_group", "command", "store"], error.Tags.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("postgresql", error.Tags["store"]);
        Assert.Equal("update", error.Tags["command"]);
        Assert.Equal("billing", error.Tags["collection_group"]);
        var duration = Assert.Single(measurements, m => m.Instrument == "lari.store.duration" && m.Tags["store"] == "mongodb");
        Assert.Equal(0.25, duration.Value, precision: 6);
    }
}
