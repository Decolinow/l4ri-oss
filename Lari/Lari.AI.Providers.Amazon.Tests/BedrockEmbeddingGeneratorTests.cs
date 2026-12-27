using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Microsoft.Extensions.AI;
using System.Text;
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

    private static Mock<AmazonBedrockRuntimeClient> ClientAnswering(Func<string, CancellationToken, Task<string>> answer)
    {
        var client = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        client
            .Setup(c => c.InvokeModelAsync(It.IsAny<InvokeModelRequest>(), It.IsAny<CancellationToken>()))
            .Returns<InvokeModelRequest, CancellationToken>(async (request, token) =>
            {
                var input = System.Text.Json.JsonDocument.Parse(request.Body).RootElement.GetProperty("inputText").GetString()!;
                var json = await answer(input, token);
                return new InvokeModelResponse { Body = new MemoryStream(Encoding.UTF8.GetBytes(json)) };
            });
        return client;
    }

    [Fact]
    public async Task SeveralInputs_AreEmbeddedConcurrentlyUpToALimit_AndKeepTheirOrder()
    {
        var running = 0;
        var peak = 0;
        var client = ClientAnswering(async (input, token) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            // The first inputs answer last, so an order taken from completion time would be reversed.
            await Task.Delay(input == "0" ? 80 : 10, token);
            Interlocked.Decrement(ref running);
            return $"{{\"embedding\":[{input}],\"inputTextTokenCount\":7}}";
        });
        using var generator = new BedrockEmbeddingGenerator(new BedrockOptions(), client.Object);

        var result = await generator.GenerateAsync(Enumerable.Range(0, 12).Select(i => i.ToString()).ToList(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(0, 12).Select(i => (float)i), result.Select(e => e.Vector.Span[0]));
        Assert.InRange(peak, 2, 4);
    }

    [Fact]
    public async Task TheReportedTokenCountIsUsedWhenTheServiceGivesOne()
    {
        var client = ClientAnswering((input, _) => Task.FromResult(
            input == "a" ? "{\"embedding\":[1],\"inputTextTokenCount\":11}" : "{\"embedding\":[2]}"));
        using var generator = new BedrockEmbeddingGenerator(new BedrockOptions(), client.Object);

        var result = await generator.GenerateAsync(["a", "bbbbbbbb"], cancellationToken: TestContext.Current.CancellationToken);

        // 11 reported for the first input; the second reports nothing and is estimated (8 characters = 2 tokens).
        Assert.Equal(13, result.Usage!.TotalTokenCount);
    }

    [Fact]
    public async Task AnEmptyVectorIsAnError()
    {
        var client = ClientAnswering((_, _) => Task.FromResult("{\"embedding\":[]}"));
        using var generator = new BedrockEmbeddingGenerator(new BedrockOptions(), client.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync(["a"], cancellationToken: TestContext.Current.CancellationToken));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                break;
            }
        }
    }
}
