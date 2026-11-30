using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>MongoDB <see cref="IRagCleanupStore"/> over the <c>rag_cleanup_tasks</c> collection.</summary>
public sealed class MongoRagCleanupStore : IRagCleanupStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<RagCleanupTask> _tasks;

    /// <summary>Binds the <c>rag_cleanup_tasks</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the cleanup-task collection.</param>
    public MongoRagCleanupStore(IMongoDatabase database)
    {
        _tasks = database.GetCollection<RagCleanupTask>("rag_cleanup_tasks");
    }

    /// <summary>Creates the unique <c>(TenantId, Id)</c> index and the <c>(TenantId, CreatedAt)</c> index on <c>rag_cleanup_tasks</c>.</summary>
    /// <param name="cancellationToken">Cancels the index creation calls.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _tasks.Indexes.CreateOneAsync(
            new CreateIndexModel<RagCleanupTask>(
                Builders<RagCleanupTask>.IndexKeys
                    .Ascending(task => task.TenantId)
                    .Ascending(task => task.Id),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
        await _tasks.Indexes.CreateOneAsync(
            new CreateIndexModel<RagCleanupTask>(
                Builders<RagCleanupTask>.IndexKeys
                    .Ascending(task => task.TenantId)
                    .Ascending(task => task.CreatedAt)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="task"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A task with the same id already exists under another tenant.</exception>
    public async ValueTask EnqueueAsync(
        RagCleanupTask task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        // The tenant is part of the replace filter, so a task with the same id and another tenant does not match and
        // the upsert is rejected by the unique _id index instead of overwriting it.
        try
        {
            await _tasks.ReplaceOneAsync(
                current => current.Id == task.Id && current.TenantId == task.TenantId,
                task,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException exception)
            when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new UnauthorizedAccessException(
                "The cleanup task belongs to another tenant and cannot be overwritten.",
                exception);
        }
    }

    /// <inheritdoc />
    /// <remarks>Ordered by <see cref="RagCleanupTask.CreatedAt"/> then <see cref="RagCleanupTask.Id"/>; returns an empty list without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<IReadOnlyList<RagCleanupTask>> ListAsync(
        string tenantId,
        int limit,
        CancellationToken cancellationToken = default)
        => limit <= 0
            ? []
            : await _tasks.Find(task => task.TenantId == tenantId)
                .SortBy(task => task.CreatedAt)
                .ThenBy(task => task.Id)
                .Limit(limit)
                .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await _tasks.DeleteOneAsync(
            task => task.Id == id && task.TenantId == tenantId,
            cancellationToken)).DeletedCount > 0;

    /// <inheritdoc />
    /// <remarks>Does nothing when the task does not exist for the tenant; <c>UpdatedAt</c> is set from <see cref="DateTimeOffset.UtcNow"/>.</remarks>
    public async ValueTask RecordFailureAsync(
        Guid id,
        string tenantId,
        string error,
        CancellationToken cancellationToken = default)
        => await _tasks.UpdateOneAsync(
            task => task.Id == id && task.TenantId == tenantId,
            Builders<RagCleanupTask>.Update
                .Inc(task => task.Attempts, 1)
                .Set(task => task.LastError, error)
                .Set(task => task.UpdatedAt, DateTimeOffset.UtcNow),
            cancellationToken: cancellationToken);
}
