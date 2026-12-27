using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Driver;
using Neo4j.Driver;
using Npgsql;
using Qdrant.Client;
using StackExchange.Redis;
using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

internal static class IntegrationInfrastructure
{
    // No external endpoint has a built-in value: a service is used only when its LARI_TEST_*
    // variable is set explicitly. Container-only credentials are not endpoint defaults.
    public const string ContainerNeo4jPassword = "lari-neo4j-test-pw1";

    /// <summary>Unresolvable host for tests that only register services and never connect.</summary>
    public const string RegistrationOnlyRedisConnection = "redis.invalid:6379";

    private static string? _mongoConnection;
    private static string? _redisConnection;
    private static string? _postgresConnectionString;
    private static string? _qdrantHost;
    private static int? _qdrantPort;
    private static string? _neo4jUri;
    private static string? _neo4jPassword;
    private static bool _dockerUnavailable;

    public static string MongoConnection =>
        _mongoConnection
        ?? Environment.GetEnvironmentVariable("LARI_TEST_MONGO")
        ?? string.Empty;

    public static string RedisConnection =>
        _redisConnection
        ?? Environment.GetEnvironmentVariable("LARI_TEST_REDIS")
        ?? string.Empty;

    public static string PostgresConnectionString =>
        _postgresConnectionString
        ?? Environment.GetEnvironmentVariable("LARI_TEST_POSTGRES")
        ?? string.Empty;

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

    public static bool IsMongoConfigured => !string.IsNullOrWhiteSpace(MongoConnection);

    public static bool IsRedisConfigured => !string.IsNullOrWhiteSpace(RedisConnection);

    public static bool IsPostgresConfigured => !string.IsNullOrWhiteSpace(PostgresConnectionString);

    public static bool IsQdrantConfigured => !string.IsNullOrWhiteSpace(QdrantHost) && QdrantPort > 0;

    public static bool IsNeo4jConfigured =>
        !string.IsNullOrWhiteSpace(Neo4jUri) && !string.IsNullOrWhiteSpace(Neo4jPassword);

    public static string QdrantEndpointForDiagnostics =>
        IsQdrantConfigured
            ? $"{QdrantHost}:{QdrantPort}"
            : "<not configured: set LARI_TEST_QDRANT_HOST and LARI_TEST_QDRANT_PORT>";

    public static string Neo4jEndpointForDiagnostics
    {
        get
        {
            if (!IsNeo4jConfigured)
            {
                return "<not configured: set LARI_TEST_NEO4J and LARI_TEST_NEO4J_PASSWORD>";
            }

            if (!Uri.TryCreate(Neo4jUri, UriKind.Absolute, out var endpoint))
            {
                return "configured Neo4j endpoint";
            }

            var port = endpoint.IsDefaultPort ? 7687 : endpoint.Port;
            return $"{endpoint.Host}:{port}";
        }
    }

    public static string MongoEndpointForDiagnostics
    {
        get
        {
            if (!IsMongoConfigured)
            {
                return "<not configured: set LARI_TEST_MONGO>";
            }

            try
            {
                var server = MongoUrl.Create(MongoConnection).Server;
                return $"{server.Host}:{server.Port}";
            }
            catch
            {
                return "configured MongoDB endpoint";
            }
        }
    }

    public static string RedisEndpointForDiagnostics
    {
        get
        {
            if (!IsRedisConfigured)
            {
                return "<not configured: set LARI_TEST_REDIS>";
            }

            try
            {
                var endpoints = ConfigurationOptions.Parse(RedisConnection).EndPoints;
                return string.Join(",", endpoints.Select(endpoint => endpoint switch
                {
                    DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
                    IPEndPoint ip => $"{ip.Address}:{ip.Port}",
                    _ => "configured Redis endpoint",
                }));
            }
            catch
            {
                return "configured Redis endpoint";
            }
        }
    }

    public static string PostgresEndpointForDiagnostics
    {
        get
        {
            if (!IsPostgresConfigured)
            {
                return "<not configured: set LARI_TEST_POSTGRES>";
            }

            try
            {
                var connection = new NpgsqlConnectionStringBuilder(PostgresConnectionString);
                return $"{connection.Host}:{connection.Port}/{connection.Database}";
            }
            catch
            {
                return "configured PostgreSQL endpoint";
            }
        }
    }

    /// <summary>Records that no container could be started, so skip reasons can say why.</summary>
    public static void ReportDockerUnavailable() => _dockerUnavailable = true;

    internal static string DescribeMissingService(string service, string variables, bool dockerUnavailable) =>
        dockerUnavailable
            ? $"{service} is not available: Docker is not available to start a container. Start Docker or set {variables}."
            : $"{service} is not configured: set {variables}.";

    // Skips the calling test: returning null here let tests that only check for it pass without running.
    private static void SkipNotConfigured(string service, string variables)
        => Assert.Skip(DescribeMissingService(service, variables, _dockerUnavailable));

    public static void UseMongo(string connectionString) => _mongoConnection = connectionString;

    public static void UseRedis(string connectionString) => _redisConnection = connectionString;

    public static void UsePostgres(string connectionString) => _postgresConnectionString = connectionString;

    public static void UseQdrant(string host, int port)
    {
        _qdrantHost = host;
        _qdrantPort = port;
    }

    public static void UseNeo4j(string uri, string password)
    {
        _neo4jUri = uri;
        _neo4jPassword = password;
    }

    public static async Task<IMongoDatabase?> TryCreateMongoDatabaseAsync(string databaseName)
    {
        if (!IsMongoConfigured)
        {
            SkipNotConfigured("MongoDB", "LARI_TEST_MONGO");
            return null;
        }

        MongoClient? client = null;
        try
        {
            LariMongoSerialization.Configure();
            client = new MongoClient(MongoConnection);
            var database = client.GetDatabase(databaseName);
            await database.RunCommandAsync((Command<BsonDocument>)"{ping:1}");
            return database;
        }
        catch (Exception exception)
        {
            client?.Dispose();
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return null;
        }
    }

    public static async Task<bool> TryRunMongoMigrationAsync(Func<Task> migration)
    {
        try
        {
            await migration();
            return true;
        }
        catch (MongoConnectionException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
        catch (MongoExecutionTimeoutException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
        catch (TimeoutException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
    }

    public static async Task<bool> TryDropMongoDatabaseAsync(
        IMongoDatabase database,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await database.Client.DropDatabaseAsync(
                database.DatabaseNamespace.DatabaseName,
                cancellationToken);
            return true;
        }
        catch (MongoConnectionException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
        catch (MongoExecutionTimeoutException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
        catch (TimeoutException exception)
        {
            ThrowIfRequiredServiceFailure("MongoDB", MongoEndpointForDiagnostics, exception);
            return false;
        }
    }

    public static async Task<IConnectionMultiplexer?> TryConnectRedisAsync(bool failOnUnavailable = true)
    {
        if (!IsRedisConfigured)
        {
            if (failOnUnavailable)
            {
                SkipNotConfigured("Redis", "LARI_TEST_REDIS");
            }

            return null;
        }

        try
        {
            var options = ConfigurationOptions.Parse(RedisConnection);
            options.ConnectTimeout = 2000;
            options.AbortOnConnectFail = false;
            var multiplexer = await ConnectionMultiplexer.ConnectAsync(options);
            if (multiplexer.IsConnected)
            {
                return multiplexer;
            }

            await multiplexer.DisposeAsync();
            if (failOnUnavailable)
            {
                ThrowIfRequiredServiceFailure("Redis", RedisEndpointForDiagnostics);
            }
            return null;
        }
        catch (Exception exception)
        {
            if (failOnUnavailable)
            {
                ThrowIfRequiredServiceFailure("Redis", RedisEndpointForDiagnostics, exception);
            }
            return null;
        }
    }

    public static async Task<NpgsqlDataSource?> TryConnectPostgresAsync(bool failOnUnavailable = true)
    {
        if (!IsPostgresConfigured)
        {
            if (failOnUnavailable)
            {
                SkipNotConfigured("PostgreSQL", "LARI_TEST_POSTGRES");
            }

            return null;
        }

        NpgsqlDataSource? dataSource = null;
        try
        {
            dataSource = NpgsqlDataSource.Create(PostgresConnectionString);
            await using var connection = await dataSource.OpenConnectionAsync();
            return dataSource;
        }
        catch (Exception exception)
        {
            if (dataSource is not null)
            {
                await dataSource.DisposeAsync();
            }

            if (failOnUnavailable)
            {
                ThrowIfRequiredServiceFailure("PostgreSQL", PostgresEndpointForDiagnostics, exception);
            }
            return null;
        }
    }

    public static async Task<QdrantClient?> TryConnectQdrantAsync(bool failOnUnavailable = true)
    {
        if (!IsQdrantConfigured)
        {
            if (failOnUnavailable)
            {
                SkipNotConfigured("Qdrant", "LARI_TEST_QDRANT_HOST and LARI_TEST_QDRANT_PORT");
            }

            return null;
        }

        QdrantClient? client = null;
        try
        {
            client = new QdrantClient(QdrantHost, QdrantPort);
            await client.ListCollectionsAsync();
            return client;
        }
        catch (Exception exception)
        {
            client?.Dispose();
            if (failOnUnavailable)
            {
                ThrowIfRequiredServiceFailure("Qdrant", QdrantEndpointForDiagnostics, exception);
            }
            return null;
        }
    }

    public static async Task<IDriver?> TryConnectNeo4jAsync(bool failOnUnavailable = true)
    {
        if (!IsNeo4jConfigured)
        {
            if (failOnUnavailable)
            {
                SkipNotConfigured("Neo4j", "LARI_TEST_NEO4J and LARI_TEST_NEO4J_PASSWORD");
            }

            return null;
        }

        IDriver? driver = null;
        try
        {
            driver = GraphDatabase.Driver(Neo4jUri, AuthTokens.Basic("neo4j", Neo4jPassword));
            await driver.VerifyConnectivityAsync();
            return driver;
        }
        catch (Exception exception)
        {
            if (driver is not null)
            {
                await driver.DisposeAsync();
            }

            if (failOnUnavailable)
            {
                ThrowIfRequiredServiceFailure("Neo4j", Neo4jEndpointForDiagnostics, exception);
            }
            return null;
        }
    }

    public static string UniqueDatabaseName(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        const int maxMongoDatabaseNameLength = 63;
        const int separatorAndGuidLength = 1 + 32;
        const int maxPrefixLength = maxMongoDatabaseNameLength - separatorAndGuidLength;
        var boundedPrefix = prefix.Length <= maxPrefixLength
            ? prefix
            : prefix[..maxPrefixLength];

        return $"{boundedPrefix}_{Guid.NewGuid():N}";
    }

    private static void ThrowIfRequiredServiceFailure(
        string service,
        string endpoint,
        Exception? exception = null)
    {
        if (PersistenceIntegrationInfrastructureMode.Parse(
                Environment.GetEnvironmentVariable("LARI_TEST_INFRA_MODE")).RequiresAvailableServices)
        {
            var cause = exception is null
                ? string.Empty
                : $" Failure: {GetSafeExceptionSummary(exception)}.";
            throw new InvalidOperationException(
                $"Required integration service {service} at {endpoint} failed a required operation during the suite.{cause}");
        }
    }

    private static string GetSafeExceptionSummary(Exception exception)
    {
        var causes = new List<string>();
        for (var current = exception; current is not null && causes.Count < 4; current = current.InnerException)
        {
            var message = current.Message;
            message = Regex.Replace(
                message,
                @"(?i)(mongodb(?:\+srv)?|rediss?|postgres(?:ql)?|neo4j(?:\+s)?|bolt(?:\+s)?)://[^\s'""<>]+",
                "$1://<redacted-uri>",
                RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
            message = Regex.Replace(
                message,
                @"(?i)\b(password|passwd|pwd|username|user|token|secret|api[_-]?key)\b(\s*[:=]\s*)[^\s,;&]+",
                "$1$2<redacted>",
                RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
            message = Regex.Replace(message, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
            if (message.Length > 400)
            {
                message = message[..400] + "…";
            }

            causes.Add(string.IsNullOrWhiteSpace(message)
                ? current.GetType().Name
                : $"{current.GetType().Name}: {message}");
        }

        return string.Join(" <- ", causes);
    }
}
