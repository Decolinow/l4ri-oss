using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// R4.1/R4.3: the
/// <see cref="DefaultChunkerFactory"/> maps each
/// <see cref="ChunkingStrategyKind"/> to its concrete chunker and rejects the
/// semantic strategy when no embedding generator is available.
/// </summary>
public sealed class DefaultChunkerFactoryTests
{
    [Fact]
    public void Create_DefaultOptions_ReturnsMarkdownAwareChunker()
    {
        var chunker = new DefaultChunkerFactory().Create(new ChunkingOptions());

        Assert.IsType<MarkdownAwareChunker>(chunker);
    }

    [Fact]
    public void Create_LegacyRecursiveCharacterStrategy_ReturnsMarkdownAwareChunker()
    {
        var chunker = new DefaultChunkerFactory().Create(
            new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.RecursiveCharacter
            });

        Assert.IsType<MarkdownAwareChunker>(chunker);
    }

    [Fact]
    public void RecursiveCharacterChunker_IsNoLongerPartOfTheDocumentsAssembly()
    {
        Assert.DoesNotContain(
            typeof(MarkdownAwareChunker).Assembly.GetTypes(),
            type => type.Name == "RecursiveCharacterChunker");
    }

    [Fact]
    public void AddLariDocumentServices_RegistersTheMarkdownAwareChunkerAsTheTextChunker()
    {
        using var provider = new ServiceCollection().AddLariDocumentServices().BuildServiceProvider();

        Assert.IsType<MarkdownAwareChunker>(provider.GetRequiredService<ITextChunker>());
    }

    [Fact]
    public void Create_SemanticWithGenerator_ReturnsSemanticChunker()
    {
        var chunker = new DefaultChunkerFactory(new CapturingEmbeddingGenerator()).Create(
            new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                SemanticBreakpointPercentile = 0.9
            });

        Assert.IsType<SemanticSimilarityChunker>(chunker);
    }

    [Fact]
    public void Create_SemanticWithoutGenerator_ThrowsNotSupported()
    {
        var factory = new DefaultChunkerFactory();

        var exception = Assert.Throws<NotSupportedException>(() =>
            factory.Create(
                new ChunkingOptions
                {
                    Strategy = ChunkingStrategyKind.SemanticSimilarity
                }));

        Assert.Contains("requires an embedding generator", exception.Message);
    }

    [Fact]
    public void Create_NullOptions_ThrowsArgumentNull()
    {
        Assert.Throws<ArgumentNullException>(
            () => new DefaultChunkerFactory().Create(null!));
    }

    [Fact]
    public async Task ChunkAsync_SemanticChunkerReportsChunkingUsage()
    {
        // the semantic chunker attributes its embedding
        // calls as Chunking with the exact token count reported by the generator.
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));
        var generator = new CapturingEmbeddingGenerator
        {
            Usage = new UsageDetails { TotalTokenCount = 88 }
        };
        var chunker = new SemanticSimilarityChunker(
            generator,
            breakpointPercentileThreshold: 0.5,
            tracker,
            tenantId: "tenant-e5",
            embeddingModuleName: "zai");

        var chunks = await chunker.ChunkAsync(
            "First sentence stands alone. Second sentence follows. Third ends here.",
            maxTokensPerChunk: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(chunks);
        var records = await store.ListAsync("tenant-e5", cancellationToken: TestContext.Current.CancellationToken);
        var record = Assert.Single(records);
        Assert.Equal(EmbeddingUsagePurpose.Chunking, record.Purpose);
        Assert.Equal(88, record.Tokens);
        Assert.Equal("zai", record.ModuleName);
    }

    [Fact]
    public async Task Factory_CreateWithTenant_WiresChunkingUsageTracking()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));
        var generator = new CapturingEmbeddingGenerator
        {
            Usage = new UsageDetails { TotalTokenCount = 42 }
        };
        var factory = new DefaultChunkerFactory(generator, tracker);

        var chunker = factory.Create(
            new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                SemanticBreakpointPercentile = 0.5
            },
            tenantId: "tenant-e5");
        await chunker.ChunkAsync(
            "Alpha sentence stands alone. Beta sentence follows. Gamma ends here.",
            maxTokensPerChunk: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        var records = await store.ListAsync("tenant-e5", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(records);
        Assert.Equal(EmbeddingUsagePurpose.Chunking, records[0].Purpose);
        Assert.Equal(42, records[0].Tokens);
    }
}
