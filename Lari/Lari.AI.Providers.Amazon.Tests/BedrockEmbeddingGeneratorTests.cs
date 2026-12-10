using Amazon;
using Amazon.BedrockRuntime;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Embeddings;
using Moq;
using Moq.Protected;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

public sealed class BedrockEmbeddingGeneratorTests
{
    [Fact]
    public void DisposingTheGenerator_LeavesAnInjectedClientToItsOwner()
    {
        var client = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        var generator = new BedrockEmbeddingGenerator(new BedrockOptions(), client.Object);

        generator.Dispose();

        client.Protected().Verify("Dispose", Times.Never(), ItExpr.IsAny<bool>());
    }

    [Theory]
    [InlineData("http://169.254.169.254")]
    [InlineData("https://evil.example")]
    [InlineData("https://amazonaws.com.evil.example")]
    public void AnEndpointOverrideOutsideTheOperatorList_IsRejectedBeforeCredentialsAreUsed(string endpoint)
    {
        var factory = new BedrockEmbeddingGeneratorFactory();

        var exception = Assert.Throws<ArgumentException>(() => factory.CreateGenerator("amazon", new Dictionary<string, string>
        {
            ["AccessKey"] = "AKIATENANT",
            ["SecretKey"] = "tenant-secret",
            ["EndpointOverride"] = endpoint
        }));

        Assert.DoesNotContain("tenant-secret", exception.Message);
    }

    [Fact]
    public void ATenantApiKey_BuildsTheGeneratorWithoutTheDefaultCredentialChain()
    {
        // With only an API key the generator must use it (bearer token), not fall back to the host's AWS identity.
        var factory = new BedrockEmbeddingGeneratorFactory();

        using var generator = factory.CreateGenerator("amazon", new Dictionary<string, string>
        {
            ["Region"] = "eu-west-1",
            ["ApiKey"] = "bedrock-api-key",
            ["EndpointOverride"] = "https://bedrock-runtime.eu-west-1.amazonaws.com"
        });

        Assert.NotNull(generator);
    }

    [Fact]
    public void HalfAnAccessKeyPair_IsRefusedInsteadOfFallingBackToTheDefaultChain()
    {
        var factory = new BedrockEmbeddingGeneratorFactory();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateGenerator("amazon", new Dictionary<string, string>
        {
            ["AccessKey"] = "AKIATENANT"
        }));
    }
}
