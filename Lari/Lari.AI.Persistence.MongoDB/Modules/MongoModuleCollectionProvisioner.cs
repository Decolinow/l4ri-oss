using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Modules;

/// <summary>
/// MongoDB-backed <see cref="IModuleCollectionProvisioner"/>: makes the indexes a module requires exist, reconciling an existing
/// index that has the same key (or the same deterministic name) but different <c>unique</c>/<c>sparse</c> options by dropping and
/// recreating it. Safe to run concurrently from several hosts: index races are re-read and retried up to three times.
/// </summary>
public sealed class MongoModuleCollectionProvisioner : IModuleCollectionProvisioner
{
    private readonly IMongoDatabase _defaultDatabase;

    /// <summary>Creates the provisioner.</summary>
    /// <param name="defaultDatabase">The database used for requirements that do not name another database; its client is also used to reach a named one.</param>
    public MongoModuleCollectionProvisioner(IMongoDatabase defaultDatabase)
    {
        _defaultDatabase = defaultDatabase;
    }

    /// <inheritdoc/>
    /// <remarks>Does nothing when the requirement lists no indexes (the collection is not created). Index names are built as <c>field_1</c>/<c>field_-1</c> joined by underscores. Throws <see cref="InvalidOperationException"/> when an index still cannot be reconciled after three attempts.</remarks>
    public async Task ProvisionAsync(ModuleCollectionRequirement requirement, CancellationToken cancellationToken = default)
    {
        var database = requirement.DatabaseName is not null
            ? _defaultDatabase.Client.GetDatabase(requirement.DatabaseName)
            : _defaultDatabase;

        var collection = database.GetCollection<object>(requirement.CollectionName);

        if (requirement.Indexes.Count == 0)
        {
            return;
        }

        // The common path is a single durable metadata read for the whole
        // collection. Re-listing is reserved for an actual conflict/race.
        var existingIndexes = await ListIndexesAsync(collection, cancellationToken);
        foreach (var index in requirement.Indexes)
        {
            var changed = await EnsureIndexAsync(collection, index, existingIndexes, cancellationToken);
            if (changed)
            {
                existingIndexes = await ListIndexesAsync(collection, cancellationToken);
            }
        }
    }

    private static CreateIndexModel<object> BuildIndex(ModuleIndexRequirement index)
    {
        var keyBuilder = Builders<object>.IndexKeys;
        var fieldDefinitions = index.Fields.Select(field =>
            field.IsDescending
                ? keyBuilder.Descending(field.FieldName)
                : keyBuilder.Ascending(field.FieldName));
        var keys = keyBuilder.Combine(fieldDefinitions);

        return new CreateIndexModel<object>(
            keys,
            new CreateIndexOptions
            {
                Name = BuildIndexName(index),
                Unique = index.IsUnique,
                Sparse = index.IsSparse
            });
    }

    private static async Task<bool> EnsureIndexAsync(
        IMongoCollection<object> collection,
        ModuleIndexRequirement requirement,
        IReadOnlyList<BsonDocument> initialIndexes,
        CancellationToken cancellationToken)
    {
        var model = BuildIndex(requirement);
        var existingIndexes = initialIndexes;

        // The initial snapshot is durable state, not a process-local lock. On a
        // conflict/race, the catch path refreshes it before retrying so multiple
        // application instances can converge without shared in-memory state.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var sameKeyIndexes = existingIndexes
                .Where(index => index.TryGetValue("key", out var key)
                    && KeysMatch(key.AsBsonDocument, requirement))
                .ToArray();

            if (sameKeyIndexes.Any(index => OptionsMatch(index, requirement)))
            {
                return false;
            }

            // The deterministic name matches the MongoDB-generated name used by
            // previous versions. It also catches a legacy index whose key changed
            // but retained the old name.
            var expectedName = BuildIndexName(requirement);
            var conflictingIndexes = sameKeyIndexes
                .Concat(existingIndexes.Where(index =>
                    string.Equals(GetIndexName(index), expectedName, StringComparison.Ordinal)
                    && !sameKeyIndexes.Contains(index)))
                .Where(index => !string.Equals(GetIndexName(index), "_id_", StringComparison.Ordinal))
                .GroupBy(GetIndexName, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();

            foreach (var conflictingIndex in conflictingIndexes)
            {
                try
                {
                    await collection.Indexes.DropOneAsync(
                        GetIndexName(conflictingIndex),
                        cancellationToken);
                }
                catch (MongoCommandException exception) when (IsIndexRace(exception))
                {
                    // Another scaled-out host already removed or changed it. The
                    // next list/create pass verifies durable state again.
                }
            }

            try
            {
                await collection.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken);
                return true;
            }
            catch (MongoCommandException exception) when (IsIndexRace(exception))
            {
                // A concurrent creator may have won the race. If it produced the
                // requested definition, the next iteration returns successfully;
                // otherwise it reconciles the remaining conflict.
                existingIndexes = await ListIndexesAsync(collection, cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"Unable to reconcile MongoDB index '{BuildIndexName(requirement)}' after concurrent provisioning attempts.");
    }

    private static async Task<IReadOnlyList<BsonDocument>> ListIndexesAsync(
        IMongoCollection<object> collection,
        CancellationToken cancellationToken)
    {
        using var cursor = await collection.Indexes.ListAsync(cancellationToken);
        return await cursor.ToListAsync(cancellationToken);
    }

    private static bool KeysMatch(BsonDocument existingKey, ModuleIndexRequirement requirement)
    {
        if (existingKey.ElementCount != requirement.Fields.Count)
        {
            return false;
        }

        return existingKey.Elements
            .Zip(requirement.Fields, (element, field) =>
                string.Equals(element.Name, field.FieldName, StringComparison.Ordinal)
                && GetDirection(element.Value) == (field.IsDescending ? -1 : 1))
            .All(match => match);
    }

    private static bool OptionsMatch(BsonDocument existingIndex, ModuleIndexRequirement requirement)
        => GetBoolean(existingIndex, "unique") == requirement.IsUnique
        && GetBoolean(existingIndex, "sparse") == requirement.IsSparse;

    private static bool GetBoolean(BsonDocument document, string name)
        => document.TryGetValue(name, out var value) && value.IsBoolean && value.AsBoolean;

    private static int GetDirection(BsonValue value)
    {
        if (!value.IsNumeric)
        {
            return 0;
        }

        return value.ToDouble() < 0 ? -1 : 1;
    }

    private static string GetIndexName(BsonDocument index)
        => index.TryGetValue("name", out var name) && name.IsString
            ? name.AsString
            : string.Empty;

    private static string BuildIndexName(ModuleIndexRequirement requirement)
        => string.Join("_", requirement.Fields.Select(field =>
            $"{field.FieldName}_{(field.IsDescending ? -1 : 1)}"));

    private static bool IsIndexRace(MongoCommandException exception)
        => exception.Code is 27 or 68 or 85 or 86
            || exception.Message.Contains("same name", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("IndexOptionsConflict", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("IndexKeySpecsConflict", StringComparison.OrdinalIgnoreCase);
}
