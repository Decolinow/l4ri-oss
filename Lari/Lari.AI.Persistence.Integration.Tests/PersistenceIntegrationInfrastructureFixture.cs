using DotNet.Testcontainers.Builders;
using Testcontainers.MongoDb;
using Testcontainers.Neo4j;
using Testcontainers.PostgreSql;
using Testcontainers.Qdrant;
using Testcontainers.Redis;
using Xunit;

[assembly: AssemblyFixture(typeof(Lari.AI.Persistence.Integration.Tests.PersistenceIntegrationInfrastructureFixture))]

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Owns only the disposable services required by OSS persistence adapter contracts.</summary>
/// <remarks>
/// <c>LARI_TEST_INFRA_MODE</c> accepts <c>auto</c> (default), <c>external</c>,
/// or <c>testcontainers</c>. The fixture provisions MongoDB, Redis, PostgreSQL,
/// Neo4j, and Qdrant only when required. It never manages services in another
/// repository or Kubernetes cluster. External services are used only when their
/// <c>LARI_TEST_*</c> variable is set explicitly; there are no built-in endpoints.
/// In <c>auto</c> mode a missing Docker runtime leaves the service unconfigured, so
/// the tests that need it skip; any other container failure still fails the run.
/// </remarks>
public sealed class PersistenceIntegrationInfrastructureFixture : IAsyncLifetime
{
    private const string MongoDbImage = "mongo:8.0.32";
    private const long MongoOpenFileLimit = 64000;
    private const string RedisImage = "redis:8.10.1";
    private const string PostgreSqlImage = "postgres:17.11-alpine3.23";
    private const string Neo4jImage = "neo4j:5.10";
    private const string QdrantImage = "qdrant/qdrant:v1.18.1";
    private const string PostgreSqlTestPassword = "lari-it-postgres-pw1";

    private MongoDbContainer? _mongo;
    private RedisContainer? _redis;
    private PostgreSqlContainer? _postgres;
    private Neo4jContainer? _neo4j;
    private QdrantContainer? _qdrant;

    public async ValueTask InitializeAsync()
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse(
            Environment.GetEnvironmentVariable("LARI_TEST_INFRA_MODE"));

        try
        {
            await ConfigureUnlessDockerIsMissingAsync(mode, () => ConfigureMongoAsync(mode), IntegrationInfrastructure.ReportDockerUnavailable);
            await ConfigureUnlessDockerIsMissingAsync(mode, () => ConfigureRedisAsync(mode), IntegrationInfrastructure.ReportDockerUnavailable);
            await ConfigureUnlessDockerIsMissingAsync(mode, () => ConfigurePostgresAsync(mode), IntegrationInfrastructure.ReportDockerUnavailable);
            await ConfigureUnlessDockerIsMissingAsync(mode, () => ConfigureNeo4jAsync(mode), IntegrationInfrastructure.ReportDockerUnavailable);
            await ConfigureUnlessDockerIsMissingAsync(mode, () => ConfigureQdrantAsync(mode), IntegrationInfrastructure.ReportDockerUnavailable);
        }
        catch
        {
            try
            {
                await DisposeAsync();
            }
            catch
            {
                // Preserve the service startup error; Testcontainers also tracks
                // its own resources for cleanup if initialization was interrupted.
            }

            throw;
        }
    }

    internal static async Task ConfigureUnlessDockerIsMissingAsync(
        PersistenceIntegrationInfrastructureMode mode,
        Func<Task> configure,
        Action onDockerMissing)
    {
        try
        {
            await configure();
        }
        catch (DockerUnavailableException) when (mode.ToleratesMissingDocker)
        {
            onDockerMissing();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception>? errors = null;
        await DisposeOwnedContainerAsync(_qdrant, exception => (errors ??= []).Add(exception));
        _qdrant = null;
        await DisposeOwnedContainerAsync(_neo4j, exception => (errors ??= []).Add(exception));
        _neo4j = null;
        await DisposeOwnedContainerAsync(_postgres, exception => (errors ??= []).Add(exception));
        _postgres = null;
        await DisposeOwnedContainerAsync(_redis, exception => (errors ??= []).Add(exception));
        _redis = null;
        await DisposeOwnedContainerAsync(_mongo, exception => (errors ??= []).Add(exception));
        _mongo = null;

        if (errors is not null)
        {
            throw new AggregateException("One or more persistence integration containers could not be removed.", errors);
        }
    }

    private async Task ConfigureMongoAsync(PersistenceIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalMongoAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        _mongo = new MongoDbBuilder(MongoDbImage)
            .WithUsername(string.Empty)
            .WithPassword(string.Empty)
            // A fresh Docker Engine starts containers with an open-file limit of 1024, under which mongod aborts while
            // the persistence suite runs (fatal assertion in diagnostic data capture, exit code 139). The fixture sets the
            // limit itself so the suite does not depend on the daemon's default-ulimits.
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new global::Docker.DotNet.Models.HostConfig();
                parameters.HostConfig.Ulimits =
                [
                    new global::Docker.DotNet.Models.Ulimit { Name = "nofile", Soft = MongoOpenFileLimit, Hard = MongoOpenFileLimit },
                ];
            })
            .Build();
        await _mongo.StartAsync();
        IntegrationInfrastructure.UseMongo(_mongo.GetConnectionString());
    }

    private async Task ConfigureRedisAsync(PersistenceIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalRedisAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        _redis = new RedisBuilder(RedisImage).Build();
        await _redis.StartAsync();
        IntegrationInfrastructure.UseRedis(_redis.GetConnectionString());
    }

    private async Task ConfigurePostgresAsync(PersistenceIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalPostgresAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        _postgres = new PostgreSqlBuilder(PostgreSqlImage)
            .WithDatabase("postgres")
            .WithUsername("postgres")
            .WithPassword(PostgreSqlTestPassword)
            // Every class that runs in parallel has its own pool, and the concurrency tests fill them: the default of 100 is not enough.
            .WithCommand("-c", "max_connections=500")
            .Build();
        await _postgres.StartAsync();
        IntegrationInfrastructure.UsePostgres(_postgres.GetConnectionString());
    }

    private async Task ConfigureNeo4jAsync(PersistenceIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalNeo4jAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        _neo4j = new Neo4jBuilder(Neo4jImage)
            .WithEnvironment("NEO4J_AUTH", $"neo4j/{IntegrationInfrastructure.ContainerNeo4jPassword}")
            .Build();
        await _neo4j.StartAsync();
        IntegrationInfrastructure.UseNeo4j(
            _neo4j.GetConnectionString(),
            IntegrationInfrastructure.ContainerNeo4jPassword);
    }

    private async Task ConfigureQdrantAsync(PersistenceIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalQdrantAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        _qdrant = new QdrantBuilder(QdrantImage).Build();
        await _qdrant.StartAsync();
        var grpcEndpoint = new Uri(_qdrant.GetGrpcConnectionString());
        IntegrationInfrastructure.UseQdrant(grpcEndpoint.Host, grpcEndpoint.Port);
    }

    // An external service is reused only when its LARI_TEST_* variable is set explicitly; an
    // unset variable means "not configured" and no connection is ever attempted.
    private static async Task<bool> IsExternalMongoAvailableAsync()
    {
        if (!IntegrationInfrastructure.IsMongoConfigured)
        {
            return false;
        }

        global::MongoDB.Driver.MongoClient? client = null;
        try
        {
            client = new global::MongoDB.Driver.MongoClient(IntegrationInfrastructure.MongoConnection);
            await client.GetDatabase("admin").RunCommandAsync(
                (global::MongoDB.Driver.Command<global::MongoDB.Bson.BsonDocument>)"{ping:1}");
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            client?.Dispose();
        }
    }

    private static async Task<bool> IsExternalRedisAvailableAsync()
    {
        await using var client = await IntegrationInfrastructure.TryConnectRedisAsync(failOnUnavailable: false);
        return client is not null;
    }

    private static async Task<bool> IsExternalPostgresAvailableAsync()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync(failOnUnavailable: false);
        return dataSource is not null;
    }

    private static async Task<bool> IsExternalNeo4jAvailableAsync()
    {
        var driver = await IntegrationInfrastructure.TryConnectNeo4jAsync(failOnUnavailable: false);
        if (driver is null)
        {
            return false;
        }

        await driver.DisposeAsync();
        return true;
    }

    private static async Task<bool> IsExternalQdrantAvailableAsync()
    {
        var client = await IntegrationInfrastructure.TryConnectQdrantAsync(failOnUnavailable: false);
        if (client is null)
        {
            return false;
        }

        client.Dispose();
        return true;
    }

    private static async Task DisposeOwnedContainerAsync(
        IAsyncDisposable? container,
        Action<Exception> onError)
    {
        if (container is null)
        {
            return;
        }

        try
        {
            await container.DisposeAsync();
        }
        catch (Exception exception)
        {
            onError(exception);
        }
    }
}

internal readonly record struct PersistenceIntegrationInfrastructureMode(
    bool UsesExternal,
    bool UsesContainers,
    bool RequiresAvailableServices)
{
    public bool ToleratesMissingDocker => UsesExternal && UsesContainers;

    public static PersistenceIntegrationInfrastructureMode Parse(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => new(true, true, true),
            "external" => new(true, false, false),
            "testcontainers" => new(false, true, true),
            _ => throw new InvalidOperationException(
                "LARI_TEST_INFRA_MODE must be 'auto', 'external', or 'testcontainers'.")
        };
}
