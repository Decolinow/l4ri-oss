
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.LocalEcho.Tests;

public sealed class LocalEchoEmbeddingTests
{
    private static float Cosine(ReadOnlyMemory<float> a, ReadOnlyMemory<float> b)
    {
        var x = a.Span;
        var y = b.Span;
        var dot = 0f;
        for (var i = 0; i < x.Length; i++)
        {
            dot += x[i] * y[i];
        }

        return dot;
    }

    [Fact]
    public async Task Embeddings_AreDeterministicUnitVectorsOfTheRequestedSize()
    {
        using var generator = new LocalEchoEmbeddingGenerator();

        var first = await generator.GenerateAsync(["The cat sat on the mat."], cancellationToken: TestContext.Current.CancellationToken);
        var second = await generator.GenerateAsync(["The cat sat on the mat."], cancellationToken: TestContext.Current.CancellationToken);
        var small = await generator.GenerateAsync(
            ["The cat sat on the mat."],
            new EmbeddingGenerationOptions { Dimensions = 64 },
            TestContext.Current.CancellationToken);

        Assert.Equal(LocalEchoEmbeddingGenerator.DefaultDimensions, first[0].Vector.Length);
        Assert.Equal(64, small[0].Vector.Length);
        Assert.Equal(first[0].Vector.ToArray(), second[0].Vector.ToArray());
        Assert.Equal(1f, Cosine(first[0].Vector, first[0].Vector), 3);
    }

    [Fact]
    public async Task Embeddings_PlaceTextsThatShareWordsCloserThanUnrelatedTexts()
    {
        using var generator = new LocalEchoEmbeddingGenerator();

        var vectors = await generator.GenerateAsync(
            [
                "Qdrant is the vector store of the install",
                "Which vector store does the install use?",
                "Quarterly revenue grew twelve percent",
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, vectors.Count);
        Assert.True(Cosine(vectors[0].Vector, vectors[1].Vector) > Cosine(vectors[0].Vector, vectors[2].Vector));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("?!")]
    public async Task Embeddings_OfATextWithoutWords_AreStillUnitVectors(string text)
    {
        using var generator = new LocalEchoEmbeddingGenerator();

        var result = await generator.GenerateAsync([text], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1f, Cosine(result[0].Vector, result[0].Vector), 3);
    }

    [Fact]
    public void Factory_UsesTheConfiguredSizeAndTheModuleName()
    {
        var factory = new LocalEchoEmbeddingGeneratorFactory();

        using var generator = factory.CreateGenerator("local-echo", new Dictionary<string, string> { ["EmbedDimensions"] = "256" });

        Assert.Equal("local-echo", factory.ModuleName);
        Assert.Equal(256, Assert.IsType<LocalEchoEmbeddingGenerator>(generator).Metadata.DefaultModelDimensions);
    }

    [Fact]
    public void ChatClient_ReportsItsProviderNameInTheMetadata()
    {
        using var client = new LocalEchoChatClient();

        var metadata = Assert.IsType<ChatClientMetadata>(client.GetService(typeof(ChatClientMetadata)));

        Assert.Equal("local-echo", metadata.ProviderName);
        Assert.Equal("local-echo-1", metadata.DefaultModelId);
    }
}
