using Microsoft.Extensions.Configuration;

namespace Lari.AI.Hosting;

/// <summary>The primary persistence the community host selected from its configuration.</summary>
public enum CoreApiPersistence
{
    /// <summary>Process-local stores, state is lost on restart (tests, <c>dotnet run</c>).</summary>
    InMemory,

    /// <summary>MongoDB holds the core state.</summary>
    Mongo,

    /// <summary>PostgreSQL holds the core state.</summary>
    PostgreSql
}

/// <summary>Reads which primary persistence provider a host selected from its configuration.</summary>
public static class CoreApiPersistenceSelection
{
    /// <summary>The values of <c>Lari:Persistence:Provider</c>.</summary>
    public static readonly IReadOnlyList<string> Providers = ["mongodb", "postgresql", "memory"];

    /// <summary>
    /// Resolves the persistence provider: the explicit <c>Lari:Persistence:Provider</c> (<c>mongodb</c>, <c>postgresql</c>
    /// or <c>memory</c>), or, when it is unset, the inference (a MongoDB connection string, then
    /// <c>ConnectionStrings:Postgres</c>, then memory). Redis is never a provider: alone it means memory plus Redis locks.
    /// </summary>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>The selected persistence.</returns>
    /// <exception cref="InvalidOperationException">The value is not supported, or the connection string the provider needs is missing.</exception>
    public static CoreApiPersistence ResolveProvider(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var mongo = configuration.GetConnectionString("Mongo");
        var postgres = configuration.GetConnectionString("Postgres");
        var provider = configuration["Lari:Persistence:Provider"]?.Trim();

        if (string.IsNullOrEmpty(provider))
        {
            if (!string.IsNullOrWhiteSpace(mongo)) return CoreApiPersistence.Mongo;
            if (!string.IsNullOrWhiteSpace(postgres)) return CoreApiPersistence.PostgreSql;
            return CoreApiPersistence.InMemory;
        }

        var allowed = string.Join(", ", Providers);
        switch (provider.ToLowerInvariant())
        {
            case "mongodb":
                return Require(mongo, "ConnectionStrings:Mongo", provider, CoreApiPersistence.Mongo);
            case "postgresql":
                return Require(postgres, "ConnectionStrings:Postgres", provider, CoreApiPersistence.PostgreSql);
            case "memory":
                return CoreApiPersistence.InMemory;
            default:
                throw new InvalidOperationException(
                    $"Lari:Persistence:Provider '{provider}' is not supported. Allowed values: {allowed}.");
        }

        static CoreApiPersistence Require(string? connectionString, string key, string provider, CoreApiPersistence result)
            => string.IsNullOrWhiteSpace(connectionString)
                ? throw new InvalidOperationException(
                    $"Lari:Persistence:Provider is '{provider}' but {key} is not configured.")
                : result;
    }
}
