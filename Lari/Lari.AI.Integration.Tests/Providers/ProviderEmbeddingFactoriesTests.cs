using Amazon;
using Amazon.BedrockRuntime;
using Google.Cloud.AIPlatform.V1;
using Lari.AI.Providers.Amazon.Embeddings;
using Lari.AI.Providers.Google.Embeddings;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Embeddings;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Integration.Tests.Providers;

/// <summary>
/// Per-factory unit tests for the embedding generator factories added in
/// config â†’ generator, with missing/blank parameters
/// falling back to the declared defaults instead of throwing.
/// </summary>
public class ProviderEmbeddingFactoriesTests
{
    [Fact]
    public void ZAIEmbeddingGeneratorFactory_UsesEmbedModelWhenPresent()
    {
        var factory = new ZAIEmbeddingGeneratorFactory();
        var generator = (ZAIEmbeddingGenerator)factory.CreateGenerator("zai", new Dictionary<string, string>
        {
            ["ApiKey"] = "key",
            ["Model"] = "glm-4.5",
            ["EmbedModel"] = "z-embedding-2"
        });

        Assert.Equal("z-embedding-2", generator.Metadata.DefaultModelId);
        Assert.Equal("zai", generator.Metadata.ProviderName);
        Assert.Equal(new Uri("https://api.z.ai/api/paas/v4"), generator.Metadata.ProviderUri);
    }

    [Fact]
    public void ZAIEmbeddingGeneratorFactory_FallsBackToModelWhenEmbedModelMissing()
    {
        var factory = new ZAIEmbeddingGeneratorFactory();
        var generator = (ZAIEmbeddingGenerator)factory.CreateGenerator("zai", new Dictionary<string, string>
        {
            ["ApiKey"] = "key",
            ["Model"] = "glm-4.5"
        });

        Assert.Equal("glm-4.5", generator.Metadata.DefaultModelId);
    }

    [Fact]
    public void ZAIEmbeddingGeneratorFactory_OnlyTheKey_FallsBackToDefaults()
    {
        var factory = new ZAIEmbeddingGeneratorFactory();
        Assert.Throws<KeyNotFoundException>(() => factory.CreateGenerator("zai", new Dictionary<string, string>()));
        var generator = (ZAIEmbeddingGenerator)factory.CreateGenerator("zai", new Dictionary<string, string> { ["ApiKey"] = "test-key" });

        Assert.Equal(string.Empty, generator.Metadata.DefaultModelId);
        Assert.Equal(new Uri(ZAIOptions.DefaultBaseUrl), generator.Metadata.ProviderUri);
    }

    [Fact]
    public void VertexAIEmbeddingGeneratorFactory_UsesEmbedModelAndDefaults()
    {
        var factory = new VertexAIEmbeddingGeneratorFactory(new Mock<PredictionServiceClient>().Object);
        var generator = (VertexAIEmbeddingGenerator)factory.CreateGenerator("google", new Dictionary<string, string>
        {
            ["ProjectId"] = "project-1",
            ["Location"] = "europe-west4",
            ["EmbedModel"] = "text-embedding-005"
        });

        Assert.Equal("text-embedding-005", generator.Metadata.DefaultModelId);
        Assert.Equal("vertex-ai", generator.Metadata.ProviderName);
    }

    [Fact]
    public void VertexAIEmbeddingGeneratorFactory_OnlyTheProject_UsesDeclaredDefaults()
    {
        var factory = new VertexAIEmbeddingGeneratorFactory(new Mock<PredictionServiceClient>().Object);
        var missing = Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateGenerator("google", new Dictionary<string, string>()));
        Assert.Contains("ProjectId", missing.Message);
        var generator = (VertexAIEmbeddingGenerator)factory.CreateGenerator("google", new Dictionary<string, string> { ["ProjectId"] = "test-project" });

        Assert.Equal("text-embedding-005", generator.Metadata.DefaultModelId);
    }

    [Fact]
    public void BedrockEmbeddingGeneratorFactory_UsesEmbedModelAndDefaults()
    {
        var factory = new BedrockEmbeddingGeneratorFactory(new AmazonBedrockRuntimeClient(RegionEndpoint.USEast1));
        var generator = (BedrockEmbeddingGenerator)factory.CreateGenerator("amazon", new Dictionary<string, string>
        {
            ["Region"] = "eu-west-1",
            ["EmbedModel"] = "cohere.embed-multilingual-v3"
        });

        Assert.Equal("cohere.embed-multilingual-v3", generator.Metadata.DefaultModelId);
        Assert.Equal("amazon-bedrock", generator.Metadata.ProviderName);
    }

    [Fact]
    public void BedrockEmbeddingGeneratorFactory_EmptyConfig_UsesDeclaredDefaults()
    {
        var factory = new BedrockEmbeddingGeneratorFactory(new AmazonBedrockRuntimeClient(RegionEndpoint.USEast1));
        var generator = (BedrockEmbeddingGenerator)factory.CreateGenerator("amazon", new Dictionary<string, string>());

        Assert.Equal("amazon.titan-embed-text-v2:0", generator.Metadata.DefaultModelId);
    }

    [Fact]
    public void OpenRouterEmbeddingGeneratorFactory_OnlyTheKey_FallsBackToDefaults()
    {
        var factory = new OpenRouterEmbeddingGeneratorFactory();
        Assert.Throws<KeyNotFoundException>(() => factory.CreateGenerator("openrouter", new Dictionary<string, string>()));
        var generator = (OpenRouterEmbeddingGenerator)factory.CreateGenerator("openrouter", new Dictionary<string, string> { ["ApiKey"] = "test-key" });

        Assert.Equal(OpenRouterOptions.DefaultEmbedModel, generator.Metadata.DefaultModelId);
        Assert.Equal(new Uri(OpenRouterOptions.DefaultBaseUrl), generator.Metadata.ProviderUri);
    }

    [Fact]
    public void OpenRouterEmbeddingGeneratorFactory_UsesApiKeyAndEmbedModelWhenPresent()
    {
        var factory = new OpenRouterEmbeddingGeneratorFactory();
        var generator = (OpenRouterEmbeddingGenerator)factory.CreateGenerator("openrouter", new Dictionary<string, string>
        {
            ["ApiKey"] = "sk-123",
            ["EmbedModel"] = "openai/text-embedding-3-large"
        });

        Assert.Equal("openai/text-embedding-3-large", generator.Metadata.DefaultModelId);
        Assert.Equal("openrouter", generator.Metadata.ProviderName);
    }

    [Fact]
    public void ZAIEmbeddingGenerator_Metadata_FallsBackToModelWhenEmbedModelBlank()
    {
        var generator = new ZAIEmbeddingGenerator(new ZAIOptions
        {
            ApiKey = "key",
            Model = "glm-4.5",
            EmbeddingModel = string.Empty,
            BaseUrl = ZAIOptions.DefaultBaseUrl
        });

        Assert.Equal("glm-4.5", generator.Metadata.DefaultModelId);
    }
}
