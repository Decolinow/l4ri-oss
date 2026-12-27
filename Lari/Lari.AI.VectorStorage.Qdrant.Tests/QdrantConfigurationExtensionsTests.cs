using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

/// <summary><see cref="LariQdrantConfigurationExtensions.AddLariApiQdrantVectorStorage"/>: opt-in registration from <c>Modules:qdrant:*</c>.</summary>
public sealed class QdrantConfigurationExtensionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void WithoutAHost_NothingIsRegistered()
    {
        var services = new ServiceCollection();

        var returned = services.AddLariApiQdrantVectorStorage(Config());

        Assert.Same(services, returned);
        Assert.Empty(services);
    }

    [Fact]
    public void WithAHost_TheQdrantModuleAndItsFactoryAreRegistered()
    {
        var services = new ServiceCollection();

        services.AddLariApiQdrantVectorStorage(Config(("Modules:qdrant:Host", " qdrant "), ("Modules:qdrant:Port", "6334"), ("Modules:qdrant:Https", "false")));

        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<ModuleDescriptor>(), d => d.Name == "qdrant" && d.Category == ModuleCategory.VectorStorage);
        Assert.Contains(provider.GetServices<IVectorStoreFactory>(), f => f.ModuleName == "qdrant");
    }

    [Theory]
    [InlineData("http://qdrant:6334")]
    [InlineData("qdrant:6334")]
    [InlineData("[::1]")]
    public void AHostThatIsNotABareName_FailsNamingTheKeys(string host)
    {
        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(Config(("Modules:qdrant:Host", host))));

        Assert.Contains("Modules:qdrant:Host", error.Message, StringComparison.Ordinal);
        Assert.Contains("Modules:qdrant:Port", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("six")]
    [InlineData("-1")]
    public void APortOutOfRange_FailsNamingTheKey(string port)
    {
        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(Config(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Port", port))));

        Assert.Contains("Modules:qdrant:Port", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Modules:qdrant:Https")]
    [InlineData("Modules:qdrant:AllowInsecureApiKey")]
    public void ANonBooleanFlag_FailsNamingTheKey(string key)
    {
        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(Config(("Modules:qdrant:Host", "qdrant"), (key, "perhaps"))));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("qdrant")]
    [InlineData("qdrant:6334")]
    [InlineData("https://qdrant.example:443")]
    public void WithOnlyAConnectionString_TheQdrantModuleAndItsFactoryAreRegistered(string connectionString)
    {
        var services = new ServiceCollection();

        services.AddLariApiQdrantVectorStorage(Config(("ConnectionStrings:Qdrant", connectionString)));

        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<ModuleDescriptor>(), d => d.Name == "qdrant" && d.Category == ModuleCategory.VectorStorage);
        Assert.Contains(provider.GetServices<IVectorStoreFactory>(), f => f.ModuleName == "qdrant");
    }

    [Fact]
    public void AMalformedConnectionString_FailsNamingTheKey()
    {
        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(Config(("ConnectionStrings:Qdrant", "ftp://qdrant"))));

        Assert.Contains("ConnectionStrings:Qdrant", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnApiKeyWithOnlyAConnectionString_FailsBecauseNothingWouldPinTheServerThatReceivesIt()
    {
        var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLariApiQdrantVectorStorage(
            Config(("ConnectionStrings:Qdrant", "https://qdrant.example"), ("Modules:qdrant:ApiKey", "synthetic-key-value"))));

        Assert.Contains("Modules:qdrant:Host", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-key-value", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMessagesNeverCarryTheApiKey()
    {
        var error = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddLariApiQdrantVectorStorage(
                Config(("Modules:qdrant:Host", "qdrant"), ("Modules:qdrant:Port", "x"), ("Modules:qdrant:ApiKey", "synthetic-key-value"))));

        Assert.DoesNotContain("synthetic-key-value", error.Message, StringComparison.Ordinal);
    }
}
