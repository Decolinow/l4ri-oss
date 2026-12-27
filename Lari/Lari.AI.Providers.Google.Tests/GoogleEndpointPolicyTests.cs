using System.Net;
using Google.Cloud.AIPlatform.V1;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>The operator owns the host lists of the Google media base URL and the Vertex AI endpoint.</summary>
public sealed class GoogleEndpointPolicyTests
{
    private static Dictionary<string, string> Media(string? baseUrl = null)
    {
        var config = new Dictionary<string, string> { ["ProjectId"] = "project" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        return config;
    }

    private static Dictionary<string, string> Vertex(string? apiEndpoint = null, string? location = null)
    {
        var config = new Dictionary<string, string> { ["ProjectId"] = "project" };
        if (apiEndpoint is not null)
        {
            config["ApiEndpoint"] = apiEndpoint;
        }

        if (location is not null)
        {
            config["Location"] = location;
        }

        return config;
    }

    private static ServiceProvider Provider(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))
                // These tests are about endpoints; lending the host credentials has tests of its own.
                .Append(new("Lari:Providers:GoogleMedia:AllowHostCredentials", "true"))).Build());
        services.AddGoogleMediaGeneration();
        services.AddVertexAIChatClient();
        return services.BuildServiceProvider();
    }

    // ---- Google media (Imagen and Veo) ----

    [Theory]
    [InlineData("http://aiplatform.googleapis.com")]
    [InlineData("https://evil.example")]
    [InlineData("https://evilgoogleapis.com")]
    [InlineData("https://googleapis.com.evil.example")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://localhost")]
    [InlineData("https://user:pw@aiplatform.googleapis.com")]
    [InlineData("aiplatform.googleapis.com")]
    public void AMediaBaseUrlOutsideTheOperatorList_IsRejectedByImagenAndVeo(string baseUrl)
    {
        using var provider = Provider();

        var imagen = Assert.Throws<ArgumentException>(() => provider.GetServices<IImageGenerationClientFactory>().Single()
            .CreateClient("google-media", Media(baseUrl)));
        var veo = Assert.Throws<ArgumentException>(() => provider.GetServices<IVideoGenerationClientFactory>().Single()
            .CreateClient("google-media", Media(baseUrl)));

        Assert.DoesNotContain("project", imagen.Message.Replace("Google media", string.Empty));
        Assert.DoesNotContain("project", veo.Message.Replace("Google media", string.Empty));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://aiplatform.googleapis.com")]
    [InlineData("https://us-central1-aiplatform.googleapis.com")]
    [InlineData("https://europe-west4-aiplatform.googleapis.com/v1")]
    public void TheDefaultMediaEndpoints_Work(string? baseUrl)
    {
        using var provider = Provider();

        Assert.NotNull(provider.GetServices<IImageGenerationClientFactory>().Single().CreateClient("google-media", Media(baseUrl)));
        Assert.NotNull(provider.GetServices<IVideoGenerationClientFactory>().Single().CreateClient("google-media", Media(baseUrl)));
    }

    [Fact]
    public void AnOperatorListedMediaGatewayWorks_AndTwoTenantsStayIndependent()
    {
        using var provider = Provider(("Lari:Providers:GoogleMedia:AllowedBaseHosts", "psc.example.com"));
        var factory = provider.GetServices<IImageGenerationClientFactory>().Single();

        Assert.NotNull(factory.CreateClient("google-media", Media("https://psc.example.com")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("google-media", Media("https://aiplatform.googleapis.com")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("google-media", Media("https://unlisted.example")));
        Assert.NotNull(factory.CreateClient("google-media", Media("https://psc.example.com")));
    }

    [Fact]
    public void TheMediaNamedClientDoesNotFollowRedirects()
    {
        using var provider = Provider();

        using var handler = PrimaryHandler(provider, GoogleMediaHostPolicy.HttpClientName);

        Assert.False(handler.AllowAutoRedirect);
    }

    // ---- Vertex AI chat and embeddings ----

    [Theory]
    [InlineData("evil.example:443")]
    [InlineData("evilgoogleapis.com")]
    [InlineData("googleapis.com.evil.example")]
    [InlineData("http://us-central1-aiplatform.googleapis.com")]
    [InlineData("169.254.169.254")]
    [InlineData("localhost:8080")]
    [InlineData("user:pw@us-central1-aiplatform.googleapis.com")]
    public void AVertexApiEndpointOutsideTheOperatorList_IsRejectedByChatAndEmbeddingsBeforeCredentials(string apiEndpoint)
    {
        using var provider = Provider();
        var embeddingMock = new Mock<PredictionServiceClient>();
        var embeddings = new VertexAIEmbeddingGeneratorFactory(embeddingMock.Object, provider.GetRequiredService<IOptions<GoogleVertexHostPolicy>>());

        var chat = Assert.Throws<ArgumentException>(() => provider.GetServices<IChatClientFactory>()
            .Single(f => f.ModuleName == "google").CreateClient("google", Vertex(apiEndpoint)));
        var embedding = Assert.Throws<ArgumentException>(() => embeddings.CreateGenerator("google", Vertex(apiEndpoint)));

        Assert.DoesNotContain("pw", chat.Message.Replace("password", string.Empty));
        Assert.DoesNotContain("pw", embedding.Message.Replace("password", string.Empty));
    }

    [Theory]
    [InlineData("us-central1-aiplatform.googleapis.com", null)]
    [InlineData("europe-west4-aiplatform.googleapis.com:443", null)]
    [InlineData("https://aiplatform.googleapis.com", null)]
    [InlineData(null, "us-central1")]
    [InlineData(null, "europe-west4")]
    public void TheDefaultVertexEndpoints_WorkForTheEmbeddingFactory(string? apiEndpoint, string? location)
    {
        using var provider = Provider();
        var embeddings = new VertexAIEmbeddingGeneratorFactory(
            new Mock<PredictionServiceClient>().Object, provider.GetRequiredService<IOptions<GoogleVertexHostPolicy>>());

        using var generator = embeddings.CreateGenerator("google", Vertex(apiEndpoint, location));

        Assert.NotNull(generator);
    }

    [Theory]
    [InlineData("evil.example/x")]
    [InlineData("evil.example#")]
    public void ALocationThatMakesTheDerivedEndpointLeaveTheList_IsRejected(string location)
    {
        using var provider = Provider();
        var embeddings = new VertexAIEmbeddingGeneratorFactory(
            new Mock<PredictionServiceClient>().Object, provider.GetRequiredService<IOptions<GoogleVertexHostPolicy>>());

        Assert.Throws<ArgumentException>(() => embeddings.CreateGenerator("google", Vertex(null, location)));
        Assert.Throws<ArgumentException>(() => provider.GetServices<IChatClientFactory>()
            .Single(f => f.ModuleName == "google").CreateClient("google", Vertex(null, location)));
    }

    [Fact]
    public void AnOperatorListedVertexEndpointWorks_AndReplacesTheDefaultList()
    {
        using var provider = Provider(("Lari:Providers:GoogleVertex:AllowedApiEndpoints", "psc.example.com"));
        var embeddings = new VertexAIEmbeddingGeneratorFactory(
            new Mock<PredictionServiceClient>().Object, provider.GetRequiredService<IOptions<GoogleVertexHostPolicy>>());

        using var generator = embeddings.CreateGenerator("google", Vertex("psc.example.com:443"));

        Assert.NotNull(generator);
        Assert.Throws<ArgumentException>(() => embeddings.CreateGenerator("google", Vertex("us-central1-aiplatform.googleapis.com")));
    }

    [Fact]
    public void AHostWideApiEndpointOutsideTheOperatorList_FailsWhenTheOptionsAreResolved()
    {
        using var provider = Provider(("Modules:google:ApiEndpoint", "evil.example:443"));

        var exception = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IOptions<VertexAIOptions>>().Value);

        Assert.Contains("evil.example", exception.Message);
    }

    [Fact]
    public void TheEndpointPolicy_AcceptsTheCommonShapesAndRejectsTheRest()
    {
        var policy = new GoogleVertexHostPolicy();

        VertexAIEndpointPolicy.Validate(new VertexAIOptions { Location = "us-central1" }, policy);
        VertexAIEndpointPolicy.Validate(new VertexAIOptions { ApiEndpoint = "us-central1-aiplatform.googleapis.com" }, policy);
        Assert.Throws<ArgumentException>(() => VertexAIEndpointPolicy.Validate(new VertexAIOptions { ApiEndpoint = "evil.example:443" }, policy));
    }

    private static SocketsHttpHandler PrimaryHandler(IServiceProvider provider, string name)
    {
        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        return Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
    }
}
