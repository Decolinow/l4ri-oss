using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Migrations;

/// <summary>Runs the collection migrations of the registered MongoDB stores from the host start-up code.</summary>
public static class MongoMigrationExtensions
{
    /// <summary>
    /// Creates the collections and indexes of every registered MongoDB store, one migration after the other. Idempotent. Call it
    /// before the host bootstraps its data, so a unique index exists before the first row is written and an unreachable or
    /// unauthorized MongoDB fails the start with a clear message. The
    /// <see cref="MongoIndexMigrationService"/> hosted service runs the same migrations only when the host starts, after such a
    /// bootstrap; a host that runs them here does not register that service.
    /// </summary>
    /// <param name="services">The built service provider.</param>
    /// <param name="cancellationToken">Cancels the migrations.</param>
    /// <returns>A task that completes when every migration ran.</returns>
    /// <exception cref="InvalidOperationException">
    /// MongoDB could not be prepared (unreachable, credentials rejected or conflicting indexes). The message carries the exception
    /// type only: the driver message can name the server and echo parts of the connection string.
    /// </exception>
    public static async Task RunLariApiMongoMigrationsAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var migrations = services.GetServices<IMongoCollectionMigration>();
        var logger = services.GetService<ILoggerFactory>()
            ?.CreateLogger("Lari.AI.Persistence.MongoDB.Migrations");
        foreach (var migration in migrations)
        {
            logger?.LogInformation("Running Mongo collection migration {Migration}", migration.GetType().Name);
            try
            {
                await migration.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is MongoException or TimeoutException)
            {
                throw new InvalidOperationException(
                    "MongoDB could not be prepared with ConnectionStrings:Mongo (unreachable, credentials rejected or "
                    + $"conflicting indexes: {exception.GetType().Name}); startup stopped.");
            }
        }
    }
}
