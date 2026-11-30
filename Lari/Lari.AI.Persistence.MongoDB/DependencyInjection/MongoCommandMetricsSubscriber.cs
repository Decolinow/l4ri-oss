using System.Collections.Concurrent;
using Lari.AI.Core.Observability.Domain;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Events;

namespace Lari.AI.Persistence.MongoDB.DependencyInjection;

/// <summary>
/// Records <c>lari.store.duration</c> and <c>lari.store.errors</c> for every command the MongoDB driver sends, from the driver's own command
/// events (one place, no store is wrapped). The started event names the collection, which the finished events do not, so the label set of a
/// request is remembered by its request id until the command succeeds or fails. The labels come from <see cref="StoreMetricLabels"/>: a command
/// name outside the vocabulary and a collection outside the map are <c>other</c>; a collection name is never a label.
/// </summary>
public sealed class MongoCommandMetricsSubscriber
{
    // A command whose finished event never arrives (a driver bug) must not grow the map without bound.
    internal const int MaxInFlight = 10_000;

    private readonly ConcurrentDictionary<int, (string Command, string Group)> _inFlight = new();

    /// <summary>Subscribes to the command events of <paramref name="settings"/>, chaining any cluster configurator that is already set.</summary>
    public static MongoCommandMetricsSubscriber Install(MongoClientSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var subscriber = new MongoCommandMetricsSubscriber();
        var existing = settings.ClusterConfigurator;
        settings.ClusterConfigurator = builder =>
        {
            existing?.Invoke(builder);
            builder.Subscribe<CommandStartedEvent>(subscriber.OnStarted);
            builder.Subscribe<CommandSucceededEvent>(subscriber.OnSucceeded);
            builder.Subscribe<CommandFailedEvent>(subscriber.OnFailed);
        };
        return subscriber;
    }

    internal int InFlight => _inFlight.Count;

    internal void OnStarted(CommandStartedEvent started)
    {
        if (_inFlight.Count >= MaxInFlight)
        {
            return;
        }

        _inFlight[started.RequestId] = (StoreMetricLabels.MongoCommand(started.CommandName), StoreMetricLabels.Group(CollectionOf(started.CommandName, started.Command)));
    }

    internal void OnSucceeded(CommandSucceededEvent succeeded) => Finish(succeeded.RequestId, succeeded.CommandName, succeeded.Duration, failed: false);

    internal void OnFailed(CommandFailedEvent failed) => Finish(failed.RequestId, failed.CommandName, failed.Duration, failed: true);

    private void Finish(int requestId, string commandName, TimeSpan duration, bool failed)
    {
        // Without the started event (the map was full) the command is still counted, in the other group.
        var (command, group) = _inFlight.TryRemove(requestId, out var known)
            ? known
            : (StoreMetricLabels.MongoCommand(commandName), StoreMetricLabels.Other);
        StoreMetrics.Record(StoreMetrics.StoreMongoDb, command, group, duration, failed);
    }

    // The value of the command's first element is the collection for find, insert, update, delete, aggregate, count and findAndModify; a
    // getMore names its collection in the "collection" element.
    private static string? CollectionOf(string commandName, BsonDocument command)
    {
        if (string.Equals(commandName, "getMore", StringComparison.OrdinalIgnoreCase))
        {
            return command.TryGetValue("collection", out var more) && more.IsString ? more.AsString : null;
        }

        return command.ElementCount > 0 && command.GetElement(0).Value is { IsString: true } name ? name.AsString : null;
    }
}
