using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>Enablement of the configured Qdrant and Neo4j modules for the bootstrap tenant.</summary>
public sealed class ApiRagBackendExtensionsTests
{
    private const string Tenant = "default";

    private sealed class Fixture
    {
        public Mock<IModuleActivationService> Activation { get; } = new();

        public ServiceProvider Provider { get; }

        public Fixture(string[] registered, ModuleEnablementRecord[]? existing = null)
        {
            var registry = new Mock<IModuleRegistry>();
            registry.Setup(r => r.ListRegistered()).Returns(registered
                .Select(name => new ModuleDescriptor(name, ModuleCategory.VectorStorage, name)).ToArray());
            var store = new Mock<IModuleEnablementStore>();
            store.Setup(s => s.ListAsync(Tenant, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IReadOnlyList<ModuleEnablementRecord>>(existing ?? []));
            var services = new ServiceCollection();
            services.AddSingleton(registry.Object);
            services.AddSingleton(store.Object);
            services.AddSingleton(Activation.Object);
            Provider = services.BuildServiceProvider();
        }

        public void VerifyEnabled(string module, Times times)
            => Activation.Verify(
                a => a.SetEnabledAsync(Tenant, module, true, "system", It.IsAny<CancellationToken>()),
                times);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public async Task NothingConfigured_EnablesNothing()
    {
        var fixture = new Fixture(["qdrant", "neo4j"]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(Config(), cancellationToken: TestContext.Current.CancellationToken);

        fixture.Activation.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfiguredAndRegisteredBackends_AreEnabledForTheBootstrapTenant()
    {
        var fixture = new Fixture(["qdrant", "neo4j"]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("Modules:qdrant:Host", "qdrant"), ("Modules:neo4j:Uri", "bolt://neo4j:7687")),
            cancellationToken: TestContext.Current.CancellationToken);

        fixture.VerifyEnabled("qdrant", Times.Once());
        fixture.VerifyEnabled("neo4j", Times.Once());
    }

    [Fact]
    public async Task AQdrantConfiguredByItsConnectionString_IsEnabledLikeOneConfiguredByItsModuleHost()
    {
        var fixture = new Fixture(["qdrant", "neo4j"]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("ConnectionStrings:Qdrant", "http://qdrant:6334")), cancellationToken: TestContext.Current.CancellationToken);

        fixture.VerifyEnabled("qdrant", Times.Once());
        fixture.VerifyEnabled("neo4j", Times.Never());
    }

    [Fact]
    public async Task ABackendThatIsNotRegistered_IsSkipped()
    {
        var fixture = new Fixture(["neo4j"]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("Modules:qdrant:Host", "qdrant"), ("Modules:neo4j:Uri", "bolt://neo4j:7687")),
            cancellationToken: TestContext.Current.CancellationToken);

        fixture.VerifyEnabled("qdrant", Times.Never());
        fixture.VerifyEnabled("neo4j", Times.Once());
    }

    [Fact]
    public async Task AnExistingRecord_IsAnAdministratorDecisionAndIsNeverOverwritten()
    {
        var disabled = new ModuleEnablementRecord(Tenant, "qdrant", false, DateTimeOffset.UnixEpoch, "admin");
        var fixture = new Fixture(["qdrant"], [disabled]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("Modules:qdrant:Host", "qdrant")), cancellationToken: TestContext.Current.CancellationToken);

        fixture.Activation.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnExplicitEnabledFalse_WinsOverTheConfiguredEndpoint()
    {
        var fixture = new Fixture(["qdrant"]);

        await fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Enabled", "false")),
            cancellationToken: TestContext.Current.CancellationToken);

        fixture.Activation.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ANonBooleanEnabled_FailsNamingTheKey()
    {
        var fixture = new Fixture(["qdrant"]);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Provider.EnableLariApiConfiguredRagBackendsAsync(
            Config(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Enabled", "maybe")),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Modules:qdrant:Enabled", error.Message, StringComparison.Ordinal);
    }
}
