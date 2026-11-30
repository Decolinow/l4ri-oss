using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

public sealed class QdrantConnectionPolicyTests
{
    [Fact]
    public void EndpointParser_WithHostName_UsesGrpcDefaults()
    {
        var endpoint = QdrantEndpointParser.Parse("qdrant.internal");

        Assert.Equal("qdrant.internal", endpoint.Host);
        Assert.Equal(6334, endpoint.Port);
        Assert.False(endpoint.Https);
    }

    [Fact]
    public void EndpointParser_WithAbsoluteHttpsUri_UsesExplicitPortAndTls()
    {
        var endpoint = QdrantEndpointParser.Parse("https://qdrant.example.test:7443");

        Assert.Equal("qdrant.example.test", endpoint.Host);
        Assert.Equal(7443, endpoint.Port);
        Assert.True(endpoint.Https);
    }

    [Fact]
    public void EndpointParser_WithUriDefaultHttpPort_KeepsQdrantGrpcPort()
    {
        var endpoint = QdrantEndpointParser.Parse("http://qdrant.example.test");

        Assert.Equal("qdrant.example.test", endpoint.Host);
        Assert.Equal(6334, endpoint.Port);
        Assert.False(endpoint.Https);
    }

    [Theory]
    [InlineData("qdrant:6334", "qdrant", 6334, false)]
    [InlineData("qdrant:7000", "qdrant", 7000, false)]
    [InlineData("[::1]:6334", "::1", 6334, false)] // infra-guard: allow (address parsing only)
    [InlineData("qdrant.internal", "qdrant.internal", 6334, false)]
    [InlineData("https://qdrant.example.test:7443", "qdrant.example.test", 7443, true)]
    public void EndpointParser_AcceptsHostPortAndUriForms(string value, string host, int port, bool https)
    {
        var endpoint = QdrantEndpointParser.Parse(value);

        Assert.Equal(host, endpoint.Host);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal(https, endpoint.Https);
    }

    [Theory]
    [InlineData("qdrant:notaport")]
    [InlineData("qdrant:70000")]
    [InlineData("qdrant:0")]
    [InlineData("qdrant:")]
    [InlineData("ftp://x")]
    [InlineData("http://")]
    [InlineData(":6334")]
    [InlineData("[::1")]
    [InlineData("")]
    [InlineData("  ")]
    public void EndpointParser_RejectsInvalidValuesAndNeverReturnsAnEmptyHost(string value)
    {
        var exception = Assert.Throws<ArgumentException>(() => QdrantEndpointParser.Parse(value));

        Assert.Contains("ConnectionStrings:Qdrant", exception.Message);
    }

    [Fact]
    public void Registration_FromConfigurationWithHostAndPort_RegistersAClient()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Qdrant"] = "qdrant:6334" })
            .Build();
        var services = new ServiceCollection();

        services.AddLariQdrantVectorStore(configuration);

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(QdrantClient));
    }

    [Theory]
    [InlineData("qdrant:6334")]
    [InlineData("http://qdrant")]
    [InlineData("[::1]")]
    public void Factory_RejectsTenantHostThatCarriesAPortOrScheme(string host)
    {
        var factory = new QdrantVectorStoreFactory();

        Assert.Throws<ArgumentException>(
            () => factory.CreateStore("qdrant", new Dictionary<string, string> { ["Host"] = host }));
    }

    [Fact]
    public void Resolve_WithAnApiKeyAndNoExplicitHttps_UsesHttps()
    {
        var connection = QdrantConnectionPolicy.Resolve("qdrant.example.test", 6334, https: null, apiKey: "key", allowInsecureApiKey: false);

        Assert.True(connection.Https);
        Assert.Equal("key", connection.ApiKey);
    }

    [Fact]
    public void Resolve_WithoutAnApiKey_KeepsPlainHttpByDefault()
    {
        var connection = QdrantConnectionPolicy.Resolve("localhost", 6334, https: null, apiKey: null, allowInsecureApiKey: false);

        Assert.False(connection.Https);
        Assert.Null(connection.ApiKey);
    }

    [Fact]
    public void Resolve_ExplicitPlainHttpWithAnApiKey_IsRefusedByDefault()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => QdrantConnectionPolicy.Resolve("qdrant.example.test", 6334, https: false, apiKey: "key", allowInsecureApiKey: false));

        Assert.Contains("Refusing to send the Qdrant API key over plain HTTP", exception.Message);
    }

    [Fact]
    public void Resolve_ExplicitPlainHttpWithAnApiKey_IsAllowedOnlyWithTheOverrideFlag()
    {
        var connection = QdrantConnectionPolicy.Resolve("qdrant.example.test", 6334, https: false, apiKey: "key", allowInsecureApiKey: true);

        Assert.False(connection.Https);
        Assert.Equal("key", connection.ApiKey);
    }

    [Fact]
    public void Factory_RefusesPlainHttpWithAnApiKeyUnlessOverridden()
    {
        var factory = new QdrantVectorStoreFactory();
        var config = new Dictionary<string, string>
        {
            ["Host"] = "qdrant.example.test",
            ["ApiKey"] = "key",
            ["Https"] = "false",
        };

        Assert.Throws<InvalidOperationException>(() => factory.CreateStore("qdrant", config));

        config["AllowInsecureApiKey"] = "true";
        var store = factory.CreateStore("qdrant", config);
        Assert.NotNull(store);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("edge")]
    public void Descriptor_ListsAllowInsecureApiKeyAsReadOnlyWithDefaultFalse(string? name)
    {
        var services = new ServiceCollection();
        if (name is null)
        {
            services.AddLariQdrantVectorStore(host: "localhost");
        }
        else
        {
            services.AddLariQdrantVectorStore(name: name, host: "localhost");
        }

        using var provider = services.BuildServiceProvider();
        var descriptor = provider.GetServices<Lari.AI.Core.Modules.Domain.ModuleDescriptor>().Single();
        var parameter = descriptor.Parameters.Single(p => p.Name == "AllowInsecureApiKey");

        Assert.Equal("false", parameter.DefaultValue);
        Assert.True(parameter.IsReadOnly);
        Assert.False(parameter.IsSecret);
    }

    [Fact]
    public void Registration_WithAnApiKeyAndExplicitPlainHttp_FailsClosed()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(
            () => services.AddLariQdrantVectorStore(host: "qdrant.example.test", https: false, apiKey: "key"));
    }
}
