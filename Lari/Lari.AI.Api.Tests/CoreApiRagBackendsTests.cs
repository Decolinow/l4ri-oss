using System.Text.Json;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The Compose install wires the API to Qdrant (vector storage) and Neo4j (graph storage) through host configuration
/// only. These tests use exactly those keys and prove the registration, the bootstrap enablement, the backends the
/// tenant resolvers select, and the fail-fast validation, without needing a running server.
/// </summary>
public sealed class CoreApiRagBackendsTests
{
    private const string Tenant = "default";
    private const string Capability = "retrieval";
    private const string SyntheticPassword = "synthetic-neo4j-test-password";

    private static Dictionary<string, string?> ComposeSettings() => new()
    {
        ["Modules:qdrant:Host"] = "qdrant",
        ["Modules:qdrant:Port"] = "6334",
        ["Modules:qdrant:Https"] = "false",
        ["Modules:qdrant:ApiKey"] = "",
        ["Modules:neo4j:Uri"] = "bolt://neo4j:7687",
        ["Modules:neo4j:User"] = "neo4j",
        ["Modules:neo4j:Password"] = SyntheticPassword,
        ["Memory:Audit:RequireDurable"] = "false" // a test host: in-memory audit next to the Qdrant and Neo4j registrations
    };

    [Fact]
    public void WithoutEndpoints_NeitherBackendIsRegisteredAndTheDefaultVectorStoreStaysInMemory()
    {
        using var factory = new CoreApiFactory();

        var names = factory.Services.GetServices<ModuleDescriptor>().Select(descriptor => descriptor.Name).ToArray();

        Assert.DoesNotContain("qdrant", names);
        Assert.DoesNotContain("neo4j", names);
        Assert.IsType<InMemoryVectorStore>(factory.Services.GetRequiredService<IVectorStore>());
    }

    [Fact]
    public void WithComposeKeys_QdrantIsTheDefaultVectorStoreAndBothModulesAreRegistered()
    {
        using var factory = new CoreApiFactory { Settings = ComposeSettings() };

        var descriptors = factory.Services.GetServices<ModuleDescriptor>().ToArray();

        Assert.Contains(descriptors, d => d.Name == "qdrant" && d.Category == ModuleCategory.VectorStorage);
        Assert.Contains(descriptors, d => d.Name == "neo4j" && d.Category == ModuleCategory.GraphStorage);
        Assert.IsType<QdrantVectorStore>(factory.Services.GetRequiredService<IVectorStore>());
        Assert.Contains(factory.Services.GetServices<IVectorStoreFactory>(), f => f.ModuleName == "qdrant");
        Assert.Contains(factory.Services.GetServices<IGraphStoreFactory>(), f => f.ModuleName == "neo4j");
    }

    [Fact]
    public async Task WithComposeKeys_TheBootstrapTenantHasBothModulesEnabledAndResolvesToThem()
    {
        using var factory = new CoreApiFactory { Settings = ComposeSettings() };
        // Building the host and its first request runs the startup bootstrap.
        using var client = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = factory.Services;

        var enablement = services.GetRequiredService<IModuleEnablementStore>();
        Assert.True((await enablement.GetAsync(Tenant, "qdrant", cancellationToken)).IsEnabled);
        Assert.True((await enablement.GetAsync(Tenant, "neo4j", cancellationToken)).IsEnabled);

        Assert.Equal("qdrant", await services.GetRequiredService<IActiveVectorStoreProvider>()
            .GetActiveVectorStoreAsync(Tenant, Capability, cancellationToken));
        Assert.Equal("neo4j", await services.GetRequiredService<IActiveGraphStoreProvider>()
            .GetActiveGraphStoreAsync(Tenant, Capability, cancellationToken));

        Assert.IsType<QdrantVectorStore>(await services.GetRequiredService<IVectorStoreResolver>()
            .ResolveAsync(Tenant, Capability, cancellationToken));
        Assert.IsType<Neo4jGraphStoreHandle>(await services.GetRequiredService<IGraphStoreResolver>()
            .ResolveAsync(Tenant, Capability, cancellationToken));
    }

    [Fact]
    public async Task WithComposeKeys_TheAdminModuleListShowsBothEnabledWithoutEchoingTheNeo4jPassword()
    {
        await using var factory = new CoreApiFactory { Settings = ComposeSettings() };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var json = JsonDocument.Parse(body);

        foreach (var name in new[] { "qdrant", "neo4j" })
        {
            var module = json.RootElement.EnumerateArray()
                .Single(element => element.GetProperty("name").GetString() == name);
            Assert.True(module.GetProperty("isEnabled").GetBoolean(), $"{name} should be enabled for the bootstrap tenant");
        }

        Assert.DoesNotContain(SyntheticPassword, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAdministratorDecisionIsNeverOverwrittenByTheBootstrap()
    {
        using var factory = new CoreApiFactory { Settings = ComposeSettings() };
        using var client = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;
        var activation = factory.Services.GetRequiredService<IModuleActivationService>();
        await activation.SetEnabledAsync(Tenant, "qdrant", isEnabled: false, "admin", cancellationToken);

        await factory.Services.EnableLariApiConfiguredRagBackendsAsync(
            factory.Services.GetRequiredService<IConfiguration>(), Tenant, cancellationToken);

        var record = await factory.Services.GetRequiredService<IModuleEnablementStore>()
            .GetAsync(Tenant, "qdrant", cancellationToken);
        Assert.False(record.IsEnabled);
    }

    [Theory]
    [InlineData("http://qdrant")]
    [InlineData("qdrant:6334")]
    [InlineData("[::1]")]
    public void QdrantHostMustBeABareHostName(string host)
    {
        var configuration = Configuration(("Modules:qdrant:Host", host));

        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(configuration));

        Assert.Contains("Modules:qdrant:Host", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    [InlineData("-1")]
    public void QdrantPortMustBeAValidPort(string port)
    {
        var configuration = Configuration(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Port", port));

        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(configuration));

        Assert.Contains("Modules:qdrant:Port", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QdrantApiKeyOverPlainHttpIsRefusedWithoutLeakingTheKey()
    {
        const string key = "synthetic-qdrant-api-key";
        var configuration = Configuration(
            ("Modules:qdrant:Host", "qdrant"),
            ("Modules:qdrant:Https", "false"),
            ("Modules:qdrant:ApiKey", key));

        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(configuration));

        Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QdrantApiKeyOverPlainHttpIsAllowedOnlyWithTheExplicitOverride()
    {
        var configuration = Configuration(
            ("Modules:qdrant:Host", "qdrant"),
            ("Modules:qdrant:Https", "false"),
            ("Modules:qdrant:ApiKey", "synthetic-qdrant-api-key"),
            ("Modules:qdrant:AllowInsecureApiKey", "true"));

        var services = new ServiceCollection().AddLariApiQdrantVectorStorage(configuration);

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IVectorStoreFactory));
    }

    [Fact]
    public void QdrantHttpsFlagMustBeABoolean()
    {
        var configuration = Configuration(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Https", "maybe"));

        Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(configuration));
    }

    [Theory]
    [InlineData("http://neo4j:7474")]
    [InlineData("neo4j:7687")]
    [InlineData("bolt://user:pass@neo4j:7687")]
    [InlineData("bolt://")]
    public void Neo4jUriMustBeABoltUriWithoutCredentials(string uri)
    {
        var configuration = Configuration(
            ("Modules:neo4j:Uri", uri),
            ("Modules:neo4j:Password", SyntheticPassword));

        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiNeo4jGraphStorage(configuration));

        Assert.Contains("Modules:neo4j:Uri", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pass@", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Neo4jRequiresAPasswordWhenTheUriIsSet()
    {
        var configuration = Configuration(("Modules:neo4j:Uri", "bolt://neo4j:7687"), ("Modules:neo4j:Password", " "));

        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddLariApiNeo4jGraphStorage(configuration));

        Assert.Contains("Modules:neo4j:Password", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BlankEndpointsMeanNotConfigured()
    {
        // Compose passes unset variables through as empty strings.
        var configuration = Configuration(
            ("Modules:qdrant:Host", ""),
            ("Modules:neo4j:Uri", ""),
            ("Modules:neo4j:Password", ""));
        var services = new ServiceCollection();

        services.AddLariApiQdrantVectorStorage(configuration).AddLariApiNeo4jGraphStorage(configuration);

        Assert.Empty(services);
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
}

/// <summary>The durable audit check on the Api host: durable memory stores next to the in-memory audit store do not start by default.</summary>
public sealed class CoreApiDurableAuditCheckTests
{
    [Fact]
    public void QdrantAndNeo4jWithTheInMemoryAuditStore_StopTheHostWithAPreciseMessage()
    {
        using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:qdrant:Host"] = "qdrant",
                ["Modules:neo4j:Uri"] = "bolt://neo4j:7687",
                ["Modules:neo4j:Password"] = "synthetic-neo4j-test-password"
            }
        };

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var message = (failure as InvalidOperationException ?? failure.GetBaseException() as InvalidOperationException)?.Message ?? failure.ToString();
        Assert.Contains("Qdrant vector store", message, StringComparison.Ordinal);
        Assert.Contains("Memory:Audit:RequireDurable", message, StringComparison.Ordinal);
    }
}
