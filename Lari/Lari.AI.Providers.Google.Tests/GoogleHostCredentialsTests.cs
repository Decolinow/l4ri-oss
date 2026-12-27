using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Lari.AI.Providers.Google.Embeddings;
using Lari.AI.Providers.Google.Media;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>Vertex AI modules have no credentials of their own, so they use the host's only when the operator allows it.</summary>
public sealed class GoogleHostCredentialsTests
{
    private static readonly Dictionary<string, string> Config = new() { ["ProjectId"] = "project" };

    [Fact]
    public void EveryVertexFactoryRefusesTheHostCredentialsByDefault()
    {
        Action[] creations =
        [
            () => new VertexAIChatClientFactory().CreateClient("google", Config),
            () => new VertexAIEmbeddingGeneratorFactory().CreateGenerator("google", Config),
            () => new GoogleImagenGenerationClientFactory(new NoHttpClients()).CreateClient("google-media", Config),
            () => new GoogleVeoGenerationClientFactory(new NoHttpClients()).CreateClient("google-media", Config),
        ];

        foreach (var create in creations)
        {
            var error = Assert.Throws<LariException>(create);
            Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
            Assert.Contains("AllowHostCredentials", error.Message);
        }
    }

    [Fact]
    public void TheOperatorSwitchIsReadFromHostConfiguration()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Providers:GoogleVertex:AllowHostCredentials"] = "true",
            ["Lari:Providers:GoogleMedia:AllowHostCredentials"] = "true"
        }).Build());
        services.AddVertexAIChatClient();
        services.AddGoogleMediaGeneration();
        using var provider = services.BuildServiceProvider();

        Assert.True(provider.GetRequiredService<IOptions<GoogleVertexHostPolicy>>().Value.AllowHostCredentials);
        Assert.True(provider.GetRequiredService<IOptions<GoogleMediaHostPolicy>>().Value.AllowHostCredentials);
    }

    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
