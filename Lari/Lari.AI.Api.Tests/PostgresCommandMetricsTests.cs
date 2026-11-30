using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// PostgreSQL latency and errors through the Npgsql data source hooks. These tests need no database: a fake command supplies the
/// statement, and a stand-in activity of the <c>Npgsql</c> source plays the command's span that Npgsql would start and stop.
/// Npgsql 10's own meter (<c>db.client.operation.duration</c>) has no statement kind or table group, which is why the hooks exist.
/// </summary>
[Collection("PostgresCommandMetrics")]
public sealed class PostgresCommandMetricsTests
{
    private static readonly ActivitySource FakeNpgsql = new("Npgsql");

    private sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, string> Tags);

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        public List<Measurement> Measurements { get; } = [];

        public Recorder()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == StoreMetrics.MeterName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
            _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
            _listener.Start();
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
            lock (Measurements) Measurements.Add(new Measurement(instrument.Name, value, map));
        }

        public void Dispose() => _listener.Dispose();
    }

    private static Activity StartCommandActivity(string sql, bool labelled = true)
    {
        PostgresCommandMetrics.EnsureListener();
        var activity = FakeNpgsql.StartActivity("fake command", ActivityKind.Client);
        Assert.NotNull(activity);
        if (labelled)
        {
            using var command = new NpgsqlCommand(sql);
            PostgresCommandMetrics.Label(activity, command.CommandText);
        }

        return activity;
    }

    [Fact]
    public void ASelectOnABackgroundActionTable_RecordsTheDurationWithTheFixedLabels()
    {
        using var recorder = new Recorder();

        var activity = StartCommandActivity("SELECT action_json FROM lari_background_actions WHERE tenant_id = @tenant");
        activity.Stop();

        var duration = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.duration");
        Assert.Equal(["collection_group", "command", "store"], duration.Tags.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("postgresql", duration.Tags["store"]);
        Assert.Equal("select", duration.Tags["command"]);
        Assert.Equal("runs", duration.Tags["collection_group"]);
        Assert.DoesNotContain(recorder.Measurements, m => m.Instrument == "lari.store.errors");
    }

    [Fact]
    public void ACommandThatFails_CountsTheErrorWithTheSameLabels()
    {
        using var recorder = new Recorder();

        var activity = StartCommandActivity("UPDATE lari_budgets SET limit_value = 1 WHERE id = @id");
        activity.SetStatus(ActivityStatusCode.Error);
        activity.Stop();

        var error = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.errors");
        Assert.Equal("update", error.Tags["command"]);
        Assert.Equal("billing", error.Tags["collection_group"]);
    }

    [Fact]
    public void ATableTheMapDoesNotKnow_AndAStatementOutsideTheVocabulary_AreOther()
    {
        using var recorder = new Recorder();

        StartCommandActivity("SELECT * FROM acme_private_table").Stop();
        StartCommandActivity("CREATE TABLE IF NOT EXISTS lari_tenants (id TEXT)").Stop();

        var durations = recorder.Measurements.Where(m => m.Instrument == "lari.store.duration").ToList();
        Assert.Contains(durations, m => m.Tags["command"] == "select" && m.Tags["collection_group"] == "other");
        Assert.Contains(durations, m => m.Tags["command"] == "other" && m.Tags["collection_group"] == "other");
        Assert.DoesNotContain(durations.SelectMany(m => m.Tags.Values), v => v.Contains("acme", StringComparison.Ordinal));
    }

    [Fact]
    public void ANpgsqlActivityWithoutOurLabels_ForExampleADataSourceTheHostCreated_IsNotMeasured()
    {
        using var recorder = new Recorder();

        StartCommandActivity("SELECT 1", labelled: false).Stop();

        Assert.Empty(recorder.Measurements);
    }

    [Fact]
    public void CreateDataSource_BuildsWithTheHooksWithoutConnecting()
    {
        using var dataSource = PostgresCommandMetrics.CreateDataSource("Host=localhost;Database=lari;Username=lari;Password=not-used");

        Assert.NotNull(dataSource);
    }
}
