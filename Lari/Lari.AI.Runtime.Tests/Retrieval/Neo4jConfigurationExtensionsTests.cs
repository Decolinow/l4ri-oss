using Lari.AI.Core.Modules.Domain;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval;

/// <summary><see cref="LariNeo4jConfigurationExtensions.AddLariApiNeo4jGraphStorage"/>: opt-in registration from <c>Modules:neo4j:*</c>.</summary>
public sealed class Neo4jConfigurationExtensionsTests
{
    private const string SyntheticPassword = "synthetic-neo4j-test-password";

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void WithoutAUri_NothingIsRegistered()
    {
        var services = new ServiceCollection();

        var returned = services.AddLariApiNeo4jGraphStorage(Config());

        Assert.Same(services, returned);
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("bolt://neo4j:7687")]
    [InlineData("neo4j+s://graph.example.test")]
    [InlineData("BOLT+SSC://neo4j:7687")]
    public void WithAnAcceptedUri_TheGraphModuleIsRegistered(string uri)
    {
        var services = new ServiceCollection();

        services.AddLariApiNeo4jGraphStorage(Config(("Modules:neo4j:Uri", uri), ("Modules:neo4j:Password", SyntheticPassword)));

        Assert.Contains(services, d => d.ServiceType == typeof(ModuleDescriptor)
            && d.ImplementationInstance is ModuleDescriptor { Name: "neo4j", Category: ModuleCategory.GraphStorage });
    }

    [Theory]
    [InlineData("http://neo4j:7687")]
    [InlineData("neo4j")]
    [InlineData("bolt://user:pass@neo4j:7687")]
    public void AUriThatIsNotAcceptable_FailsNamingTheKeyAndNeverEchoesTheValue(string uri)
    {
        var error = Assert.Throws<ArgumentException>(() => new ServiceCollection()
            .AddLariApiNeo4jGraphStorage(Config(("Modules:neo4j:Uri", uri), ("Modules:neo4j:Password", SyntheticPassword))));

        Assert.Contains("Modules:neo4j:Uri", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pass@", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AUriWithoutAPassword_FailsNamingBothKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddLariApiNeo4jGraphStorage(Config(("Modules:neo4j:Uri", "bolt://neo4j:7687"))));

        Assert.Contains("Modules:neo4j:Password", error.Message, StringComparison.Ordinal);
        Assert.Contains("Modules:neo4j:Uri", error.Message, StringComparison.Ordinal);
    }
}
