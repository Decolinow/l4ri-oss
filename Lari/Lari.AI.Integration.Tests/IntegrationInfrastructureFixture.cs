using Testcontainers.Neo4j;
using Testcontainers.Qdrant;
using Xunit;

[assembly: AssemblyFixture(typeof(Lari.AI.Integration.Tests.IntegrationInfrastructureFixture))]

namespace Lari.AI.Integration.Tests;

/// <summary>Provides only the generic graph and vector services needed by Core integration scenarios.</summary>
/// <remarks>
/// <c>LARI_TEST_INFRA_MODE</c> accepts <c>auto</c> (default), <c>external</c>,
/// or <c>testcontainers</c>. This fixture owns only Neo4j and Qdrant; application
/// databases, brokers and domain-specific services are provisioned separately.
/// External services are used only when their <c>LARI_TEST_*</c> variable is set
/// explicitly; there are no built-in endpoints.
/// </remarks>
public sealed class IntegrationInfrastructureFixture : IAsyncLifetime
{
    private const string Neo4jContainerPassword = "lari-testcontainers-pw1";
    private QdrantContainer? _qdrant;
    private Neo4jContainer? _neo4j;

    public async ValueTask InitializeAsync()
    {
        var mode = IntegrationInfrastructureMode.Parse(
            Environment.GetEnvironmentVariable("LARI_TEST_INFRA_MODE"));

        try
        {
            await ConfigureQdrantAsync(mode);
            await ConfigureNeo4jAsync(mode);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_qdrant is not null)
        {
            await _qdrant.DisposeAsync();
        }

        if (_neo4j is not null)
        {
            await _neo4j.DisposeAsync();
        }
    }

    private async Task ConfigureQdrantAsync(IntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalQdrantAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        try
        {
            _qdrant = new QdrantBuilder("qdrant/qdrant:v1.18.1").Build();
            await _qdrant.StartAsync();
            var endpoint = new Uri(_qdrant.GetGrpcConnectionString());
            IntegrationInfrastructure.UseQdrant(endpoint.Host, endpoint.Port);
        }
        catch when (!mode.RequiresContainers)
        {
            _qdrant = null;
        }
    }

    private async Task ConfigureNeo4jAsync(IntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalNeo4jAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        try
        {
            _neo4j = new Neo4jBuilder("neo4j:5.10")
                .WithEnvironment("NEO4J_AUTH", $"neo4j/{Neo4jContainerPassword}")
                .Build();
            await _neo4j.StartAsync();
            IntegrationInfrastructure.UseNeo4j(
                _neo4j.GetConnectionString(),
                Neo4jContainerPassword);
        }
        catch when (!mode.RequiresContainers)
        {
            _neo4j = null;
        }
    }

    private static async Task<bool> IsExternalQdrantAvailableAsync()
    {
        var client = await IntegrationInfrastructure.TryConnectQdrantAsync();
        if (client is null)
        {
            return false;
        }

        client.Dispose();
        return true;
    }

    private static async Task<bool> IsExternalNeo4jAvailableAsync()
    {
        var driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (driver is null)
        {
            return false;
        }

        await driver.DisposeAsync();
        return true;
    }
}

internal readonly record struct IntegrationInfrastructureMode(
    bool UsesExternal,
    bool UsesContainers,
    bool RequiresContainers)
{
    public static IntegrationInfrastructureMode Parse(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => new(true, true, false),
            "external" => new(true, false, false),
            "testcontainers" => new(false, true, true),
            _ => throw new InvalidOperationException(
                "LARI_TEST_INFRA_MODE must be 'auto', 'external', or 'testcontainers'.")
        };
}
