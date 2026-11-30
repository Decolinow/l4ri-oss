using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Persistence.MongoDB.DependencyInjection;

/// <summary>Registration helper shared by the MongoDB store registrations.</summary>
public static class MongoStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a Mongo-backed store as a singleton (both under its own
    /// concrete type and under <typeparamref name="TService"/>) and adds it to
    /// the set of <see cref="IMongoCollectionMigration"/> instances that
    /// <see cref="MongoIndexMigrationService"/> runs once at host startup.
    /// </summary>
    public static IServiceCollection AddMongoStore<TService, TImplementation>(this IServiceCollection services)
        where TService : class
        where TImplementation : class, TService, IMongoCollectionMigration
    {
        services.AddSingleton<TImplementation>();
        services.AddSingleton<TService>(sp => sp.GetRequiredService<TImplementation>());
        services.AddSingleton<IMongoCollectionMigration>(sp => sp.GetRequiredService<TImplementation>());
        return services;
    }
}
