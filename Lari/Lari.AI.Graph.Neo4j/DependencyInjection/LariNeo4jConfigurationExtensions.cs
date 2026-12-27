using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Graph.Neo4j.DependencyInjection;

/// <summary>
/// Opt-in registration of the Neo4j graph storage module from host configuration. The module is registered only when the
/// operator supplies an endpoint (<c>Modules:neo4j:Uri</c>), and the configuration is validated at registration so a
/// misspelled value fails the start instead of the first graph call. Messages name configuration keys and never carry a
/// credential. Because the values live under <c>Modules:neo4j:*</c>, they also pin the endpoint against tenant overrides
/// (host configuration wins over tenant-stored module values).
/// </summary>
public static class LariNeo4jConfigurationExtensions
{
    private static readonly string[] Neo4jSchemes =
        ["bolt", "bolt+s", "bolt+ssc", "neo4j", "neo4j+s", "neo4j+ssc"];

    /// <summary>
    /// Registers the Neo4j graph module when <c>Modules:neo4j:Uri</c> is set. Reads <c>Uri</c> (an absolute bolt or neo4j URI
    /// without credentials), <c>User</c> (default <c>neo4j</c>) and <c>Password</c> (required with the URI). The in-memory graph
    /// stays the generic default handle; a tenant uses Neo4j through module enablement or a backend binding. Does nothing when
    /// no URI is configured.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">The URI is not an absolute Neo4j URI, or carries credentials.</exception>
    /// <exception cref="InvalidOperationException">A URI is configured without a password.</exception>
    public static IServiceCollection AddLariApiNeo4jGraphStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var uri = configuration["Modules:neo4j:Uri"];
        if (string.IsNullOrWhiteSpace(uri))
        {
            return services;
        }

        uri = uri.Trim();
        ValidateNeo4jUri(uri);

        var password = configuration["Modules:neo4j:Password"];
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                "Modules:neo4j:Password must be configured when Modules:neo4j:Uri is set.");
        }

        var user = configuration["Modules:neo4j:User"];
        return services.AddLariNeo4jMemory(
            uri: uri,
            user: string.IsNullOrWhiteSpace(user) ? "neo4j" : user.Trim(),
            password: password,
            registerDefaultGraphStoreHandle: false,
            keywordAnalyzer: configuration["Modules:neo4j:KeywordAnalyzer"]);
    }

    private static void ValidateNeo4jUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            || !Neo4jSchemes.Contains(parsed.Scheme, StringComparer.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(parsed.Host))
        {
            throw new ArgumentException(
                "Modules:neo4j:Uri must be an absolute bolt://, bolt+s://, bolt+ssc://, neo4j://, neo4j+s:// or neo4j+ssc:// URI.");
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            throw new ArgumentException(
                "Modules:neo4j:Uri must not contain credentials; use Modules:neo4j:User and Modules:neo4j:Password.");
        }
    }
}
