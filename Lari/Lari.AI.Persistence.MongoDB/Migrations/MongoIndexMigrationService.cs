using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Persistence.MongoDB.Migrations;

/// <summary>
/// Runs every registered <see cref="IMongoCollectionMigration"/> exactly once,
/// during host startup and before the host starts accepting traffic
/// (<see cref="IHostedService.StartAsync"/> is awaited by the generic host before
/// the server starts listening). Collection/index creation used to happen inside
/// each store's constructor on the sync driver API, which blocked the first
/// resolution of every singleton store on its own round trip to MongoDB. Moving it
/// here makes it a single, ordered, idempotent step instead of scattered,
/// per-store overhead.
/// </summary>
public sealed class MongoIndexMigrationService(
    IEnumerable<IMongoCollectionMigration> migrations,
    ILogger<MongoIndexMigrationService> logger) : IHostedService
{
    /// <summary>Runs every registered <see cref="IMongoCollectionMigration"/> in registration order, one after the other. A failing migration stops the start of the host with its exception.</summary>
    /// <param name="cancellationToken">Aborts the startup migration.</param>
    /// <returns>A task that completes when all migrations ran; logs one debug line per migration and one information summary (count and elapsed milliseconds).</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // One line per migration is Debug (about 80 of them); the Information level gets one summary.
        var started = System.Diagnostics.Stopwatch.StartNew();
        var count = 0;
        foreach (var migration in migrations)
        {
            logger.LogDebug(
                "Running Mongo collection migration {Migration}",
                migration.GetType().Name);
            await migration.MigrateAsync(cancellationToken);
            count++;
        }

        logger.LogInformation(
            "Ran {Count} Mongo collection migrations in {ElapsedMs} ms",
            count,
            started.ElapsedMilliseconds);
    }

    /// <summary>Does nothing; the migrations are one-shot and there is nothing to stop.</summary>
    /// <param name="cancellationToken">Not used.</param>
    /// <returns>A completed task.</returns>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
