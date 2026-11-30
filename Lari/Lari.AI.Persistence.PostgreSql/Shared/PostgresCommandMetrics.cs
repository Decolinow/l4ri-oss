using System.Diagnostics;
using Lari.AI.Core.Observability.Domain;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Shared;

/// <summary>
/// Records <c>lari.store.duration</c> and <c>lari.store.errors</c> for every command and batch of the data source this package creates.
/// Npgsql has no command interceptor and its own meter (<c>db.client.operation.duration</c>) cannot say which kind of statement or which table
/// group a call touched, so the data source is built with Npgsql's tracing hooks: the enrichment callback of a command sets the labels
/// (<see cref="StoreMetricLabels.SqlCommand"/> from the first keyword of the statement, <see cref="StoreMetricLabels.SqlGroup"/> from its table)
/// on the command's activity, and one <see cref="ActivityListener"/> on the <c>Npgsql</c> source reads the duration and the error status when the
/// activity stops. A data source the host created itself carries no labels and is not measured. The listener asks for the activity's data but
/// the <c>Npgsql</c> source is not added to the trace pipeline, so no database span is exported unless the host adds that source itself.
/// </summary>
public static class PostgresCommandMetrics
{
    internal const string ActivitySourceName = "Npgsql";
    internal const string CommandTag = "lari.store.command";
    internal const string GroupTag = "lari.store.group";

    private static readonly object Gate = new();
    private static ActivityListener? _listener;

    /// <summary>Creates the data source for <paramref name="connectionString"/> with the metric hooks installed.</summary>
    public static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        EnsureListener();
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        Configure(builder);
        return builder.Build();
    }

    /// <summary>Installs the metric hooks on a builder (and the listener, once per process).</summary>
    public static void Configure(NpgsqlDataSourceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        EnsureListener();
        builder.ConfigureTracing(tracing => tracing
            .ConfigureCommandEnrichmentCallback((activity, command) => Label(activity, command.CommandText))
            .ConfigureBatchEnrichmentCallback((activity, batch) => Label(activity, batch.BatchCommands.Count > 0 ? batch.BatchCommands[0].CommandText : null)));
    }

    internal static void Label(Activity activity, string? sql)
    {
        activity.SetTag(CommandTag, StoreMetricLabels.SqlCommand(sql));
        activity.SetTag(GroupTag, StoreMetricLabels.SqlGroup(sql));
    }

    /// <summary>Records the measurement of a stopped Npgsql activity that carries the labels; any other activity is ignored.</summary>
    internal static void OnStopped(Activity activity)
    {
        if (activity.GetTagItem(CommandTag) is not string command || activity.GetTagItem(GroupTag) is not string group)
        {
            return;
        }

        StoreMetrics.Record(StoreMetrics.StorePostgreSql, command, group, activity.Duration, activity.Status == ActivityStatusCode.Error);
    }

    internal static void EnsureListener()
    {
        if (_listener is not null)
        {
            return;
        }

        lock (Gate)
        {
            if (_listener is not null)
            {
                return;
            }

            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = OnStopped
            };
            ActivitySource.AddActivityListener(listener);
            _listener = listener;
        }
    }
}
