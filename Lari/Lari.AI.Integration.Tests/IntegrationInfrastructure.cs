using Neo4j.Driver;
using Qdrant.Client;

namespace Lari.AI.Integration.Tests;

internal static class IntegrationInfrastructure
{
    // No external endpoint has a built-in value: a service is used only when its LARI_TEST_*
    // variable is set explicitly.

    private static string? _qdrantHost;
    private static int? _qdrantPort;
    private static string? _neo4jUri;
    private static string? _neo4jPassword;

    public static string QdrantHost =>
        _qdrantHost
        ?? Environment.GetEnvironmentVariable("LARI_TEST_QDRANT_HOST")
        ?? string.Empty;

    public static int QdrantPort =>
        _qdrantPort
        ?? (int.TryParse(Environment.GetEnvironmentVariable("LARI_TEST_QDRANT_PORT"), out var port)
            ? port
            : 0);

    public static string Neo4jUri =>
        _neo4jUri
        ?? Environment.GetEnvironmentVariable("LARI_TEST_NEO4J")
        ?? string.Empty;

    public static string Neo4jPassword =>
        _neo4jPassword
        ?? Environment.GetEnvironmentVariable("LARI_TEST_NEO4J_PASSWORD")
        ?? string.Empty;

    public static bool IsQdrantConfigured => !string.IsNullOrWhiteSpace(QdrantHost) && QdrantPort > 0;

    public static bool IsNeo4jConfigured =>
        !string.IsNullOrWhiteSpace(Neo4jUri) && !string.IsNullOrWhiteSpace(Neo4jPassword);

    public static string QdrantEndpointForDiagnostics =>
        IsQdrantConfigured
            ? $"{QdrantHost}:{QdrantPort}"
            : "<not configured: set LARI_TEST_QDRANT_HOST and LARI_TEST_QDRANT_PORT>";

    public static string Neo4jEndpointForDiagnostics =>
        IsNeo4jConfigured
            ? Neo4jUri
            : "<not configured: set LARI_TEST_NEO4J and LARI_TEST_NEO4J_PASSWORD>";

    internal static void UseQdrant(string host, int port)
    {
        _qdrantHost = host;
        _qdrantPort = port;
    }

    internal static void UseNeo4j(string uri, string password)
    {
        _neo4jUri = uri;
        _neo4jPassword = password;
    }

    public static async Task<QdrantClient?> TryConnectQdrantAsync()
    {
        if (!IsQdrantConfigured)
        {
            return null;
        }

        QdrantClient? client = null;
        try
        {
            client = new QdrantClient(QdrantHost, QdrantPort);
            await client.ListCollectionsAsync();
            return client;
        }
        catch
        {
            client?.Dispose();
            return null;
        }
    }

    public static async Task<IDriver?> TryConnectNeo4jAsync()
    {
        if (!IsNeo4jConfigured)
        {
            return null;
        }

        IDriver? driver = null;
        try
        {
            driver = GraphDatabase.Driver(Neo4jUri, AuthTokens.Basic("neo4j", Neo4jPassword));
            await driver.VerifyConnectivityAsync();
            return driver;
        }
        catch
        {
            if (driver is not null)
            {
                await driver.DisposeAsync();
            }

            return null;
        }
    }

    public static string UniqueDatabaseName(string prefix) => $"{prefix}_{Guid.NewGuid():N}";
}
