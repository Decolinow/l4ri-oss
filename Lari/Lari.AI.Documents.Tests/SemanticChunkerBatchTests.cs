using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>The semantic chunker embeds the sentences in requests of 64, stops when cancelled and books usage that the provider did not report.</summary>
public sealed class SemanticChunkerBatchTests
{
    private static string Sentences(int count)
        => string.Join(" ", Enumerable.Range(0, count).Select(index => $"Sentence number {index} says something."));

    [Fact]
    public async Task ThousandSentences_AreEmbeddedInSixteenRequestsOfAtMostSixtyFour()
    {
        var generator = new CountingGenerator();
        var chunker = new SemanticSimilarityChunker(generator);

        var chunks = (await chunker.ChunkAsync(Sentences(1000), 200, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.Equal(16, generator.BatchSizes.Count);
        Assert.All(generator.BatchSizes, size => Assert.True(size <= 64));
        Assert.Equal(1000, generator.BatchSizes.Sum());
        Assert.NotEmpty(chunks);
    }

    [Fact]
    public async Task ACancellationBetweenBatches_StopsBeforeTheNextRequest()
    {
        using var source = new CancellationTokenSource();
        var generator = new CountingGenerator { AfterCall = _ => source.Cancel() };
        var chunker = new SemanticSimilarityChunker(generator);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => chunker.ChunkAsync(Sentences(500), 200, 0, source.Token));

        Assert.Single(generator.BatchSizes);
    }

    [Fact]
    public async Task UsageThatTheProviderDoesNotReport_IsBookedAsAnEstimatePerBatch()
    {
        var tracker = new RecordingTracker();
        var chunker = new SemanticSimilarityChunker(new CountingGenerator(), usageTracker: tracker, tenantId: "tenant-a");

        await chunker.ChunkAsync(Sentences(100), 200, 0, TestContext.Current.CancellationToken);

        Assert.Equal(2, tracker.Calls.Count);
        Assert.All(tracker.Calls, call =>
        {
            Assert.True(call.Estimated);
            Assert.True(call.Tokens > 0);
        });
    }

    [Fact]
    public async Task AUsedUpBudget_StopsTheChunkerBeforeTheFirstEmbeddingRequest()
    {
        var generator = new CountingGenerator();
        var gate = new BlockingGate();
        var chunker = new SemanticSimilarityChunker(generator, budgetGate: gate);

        var blocked = await Assert.ThrowsAsync<SupportingCallBlockedException>(
            () => chunker.ChunkAsync(Sentences(100), 200, 0, TestContext.Current.CancellationToken));

        Assert.Equal(EmbeddingUsagePurpose.Chunking, blocked.Purpose);
        Assert.Empty(generator.BatchSizes);
    }

    [Fact]
    public async Task EveryEmbeddingRequest_IsHeldAgainstTheBudgetBeforeItIsMade()
    {
        var generator = new CountingGenerator();
        var gate = new BlockingGate { Blocks = false };
        var chunker = new SemanticSimilarityChunker(generator, budgetGate: gate);

        await chunker.ChunkAsync(Sentences(100), 200, 0, TestContext.Current.CancellationToken);

        Assert.Equal(2, gate.Holds);
        Assert.Equal(2, gate.Released);
    }

    private sealed class BlockingGate : IModelCallUsageRecorder
    {
        public bool Blocks { get; init; } = true;
        public int Holds { get; private set; }
        public int Released { get; private set; }

        public ValueTask<IAsyncDisposable> BeginCallAsync(EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
        {
            if (Blocks)
            {
                throw new SupportingCallBlockedException(purpose, "budget used up");
            }

            Holds++;
            return ValueTask.FromResult<IAsyncDisposable>(new Hold(this));
        }

        public ValueTask RecordAsync(EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        private sealed class Hold(BlockingGate owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                owner.Released++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingTracker : IEmbeddingUsageTracker
    {
        public List<(int Tokens, bool Estimated)> Calls { get; } = [];

        public ValueTask TrackAsync(
            EmbeddingUsagePurpose purpose, string tenantId, int tokens, string? moduleName = null, string? model = null,
            string? userId = null, string? sessionId = null, string? runId = null, string? agentId = null,
            string? collectionName = null, CancellationToken cancellationToken = default, bool isEstimated = false)
        {
            Assert.Equal(EmbeddingUsagePurpose.Chunking, purpose);
            Calls.Add((tokens, isEstimated));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public List<int> BatchSizes { get; } = [];

        public Action<int>? AfterCall { get; init; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var inputs = values.ToList();
            BatchSizes.Add(inputs.Count);
            AfterCall?.Invoke(BatchSizes.Count);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                inputs.Select((_, index) => new Embedding<float>(new float[] { 1f, index % 3 })).ToList()));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
