using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Embeddings;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>A module without credentials of its own never borrows the host's ambient AWS credentials by default.</summary>
public sealed class BedrockHostCredentialsTests
{
    private static readonly Dictionary<string, string> NoCredentials = new() { ["Region"] = "us-east-1" };

    [Fact]
    public void ChatFactoryRefusesAModuleWithoutCredentials()
    {
        var error = Assert.Throws<LariException>(() => new BedrockChatClientFactory().CreateClient("amazon", NoCredentials));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("AllowHostCredentials", error.Message);
    }

    [Fact]
    public void EmbeddingFactoryRefusesAModuleWithoutCredentials()
    {
        var error = Assert.Throws<LariException>(() => new BedrockEmbeddingGeneratorFactory().CreateGenerator("amazon", NoCredentials));

        Assert.Contains("AllowHostCredentials", error.Message);
    }

    [Fact]
    public void TheOperatorCanLendTheHostCredentials()
    {
        var policy = Microsoft.Extensions.Options.Options.Create(new Configuration.BedrockHostPolicy { AllowHostCredentials = true });

        Assert.NotNull(new BedrockChatClientFactory(policy).CreateClient("amazon", NoCredentials));
        Assert.NotNull(new BedrockEmbeddingGeneratorFactory(hostPolicy: policy).CreateGenerator("amazon", NoCredentials));
    }

    [Theory]
    [InlineData("AccessKey", "SecretKey")]
    [InlineData("ApiKey", null)]
    public void AModuleWithItsOwnCredentialsIsBuilt(string first, string? second)
    {
        var config = new Dictionary<string, string> { [first] = "one" };
        if (second is not null)
        {
            config[second] = "two";
        }

        Assert.NotNull(new BedrockChatClientFactory().CreateClient("amazon", config));
        Assert.NotNull(new BedrockEmbeddingGeneratorFactory().CreateGenerator("amazon", config));
    }
}
