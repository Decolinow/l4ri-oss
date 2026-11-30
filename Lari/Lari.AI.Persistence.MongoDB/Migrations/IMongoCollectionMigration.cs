namespace Lari.AI.Persistence.MongoDB.Migrations;

/// <summary>
/// Declares the collection/index setup a Mongo-backed store needs. Implemented by
/// the store itself (it already owns the typed <c>IMongoCollection&lt;T&gt;</c>
/// references) and run once, at host startup, by <see cref="MongoIndexMigrationService"/>
/// instead of blocking inside the store's constructor.
/// </summary>
public interface IMongoCollectionMigration
{
    /// <summary>Creates the collections' indexes (and any other one-time setup) the store needs; must be idempotent because it runs at every host startup.</summary>
    /// <param name="cancellationToken">Cancels the setup.</param>
    /// <returns>A task that completes when the setup has been applied.</returns>
    Task MigrateAsync(CancellationToken cancellationToken);
}
