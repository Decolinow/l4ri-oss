using Google.Cloud.AIPlatform.V1;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>The provider URI in the client metadata follows the endpoint that is really called; a missing project is a <see cref="LariException"/> that names it.</summary>
public sealed class VertexProviderUriAndRequiredParameterTests
{
    private static VertexAIChatClient Chat(VertexAIOptions options)
        => new(options, new Mock<PredictionServiceClient>().Object, new Mock<ModelServiceClient>().Object);

    private static VertexAIEmbeddingGenerator Embeddings(VertexAIOptions options)
        => new(options, new Mock<PredictionServiceClient>().Object);

    [Fact]
    public void WithoutAnEndpoint_TheProviderUriIsTheRegionalHost()
    {
        var options = new VertexAIOptions { ProjectId = "p", Location = "europe-west4" };

        Assert.Equal(new Uri("https://europe-west4-aiplatform.googleapis.com"), Chat(options).Metadata.ProviderUri);
        Assert.Equal(new Uri("https://europe-west4-aiplatform.googleapis.com"), Embeddings(options).Metadata.ProviderUri);
    }

    [Fact]
    public void AnApiEndpoint_TakesPriorityOverTheLocation()
    {
        var options = new VertexAIOptions { ProjectId = "p", Location = "europe-west4", ApiEndpoint = "aiplatform.googleapis.com" };

        Assert.Equal(new Uri("https://aiplatform.googleapis.com"), Chat(options).Metadata.ProviderUri);
        Assert.Equal(new Uri("https://aiplatform.googleapis.com"), Embeddings(options).Metadata.ProviderUri);
    }

    [Fact]
    public void AnApiEndpointWithAPort_KeepsThePort()
    {
        var options = new VertexAIOptions { ProjectId = "p", ApiEndpoint = "private.googleapis.com:443" };

        Assert.Equal("private.googleapis.com", Chat(options).Metadata.ProviderUri!.Host);
    }

    [Fact]
    public void ABlankApiEndpoint_FallsBackToTheLocation()
    {
        var options = new VertexAIOptions { ProjectId = "p", Location = "us-east5", ApiEndpoint = "  " };

        Assert.Equal(new Uri("https://us-east5-aiplatform.googleapis.com"), Chat(options).Metadata.ProviderUri);
    }

    [Fact]
    public void TheChatFactory_WithoutAProject_ThrowsALariExceptionThatNamesIt()
    {
        var error = Assert.Throws<LariException>(
            () => new VertexAIChatClientFactory().CreateClient("google", new Dictionary<string, string>()));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("'ProjectId'", error.Message);
    }

    [Fact]
    public void TheEmbeddingFactory_WithoutAProject_ThrowsALariExceptionThatNamesIt()
    {
        var factory = new VertexAIEmbeddingGeneratorFactory(new Mock<PredictionServiceClient>().Object);

        var error = Assert.Throws<LariException>(() => factory.CreateGenerator("google", new Dictionary<string, string>()));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("'ProjectId'", error.Message);
    }
}
