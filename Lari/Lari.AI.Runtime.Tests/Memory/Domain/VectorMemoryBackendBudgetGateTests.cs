using Lari.AI.Runtime.Tests.Memory.Vector;
﻿using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>The embeddings of a memory write and of a memory search pass the budget check before the call; a used-up budget skips the semantic tier.</summary>
public sealed class VectorMemoryBackendBudgetGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class BlockingRecorder : IModelCallUsageRecorder
    {
        public List<EmbeddingUsagePurpose> Asked { get; } = [];

        public ValueTask<IAsyncDisposable> BeginCallAsync(EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
        {
            Asked.Add(purpose);
            throw new SupportingCallBlockedException(purpose, "budget used up");
        }

        public ValueTask RecordAsync(EmbeddingUsagePurpose purpose, string? provider, string? model, Microsoft.Extensions.AI.UsageDetails? usage, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private static UserMemory Memory() => new("m1", "The customer prefers email.", "t1", "u1", "s1", "r1", "preference", 3, "stated", DateTimeOffset.UtcNow);

    [Fact]
    public async Task AUsedUpBudgetDefersTheVectorWriteOfAMemory()
    {
        var rag = new Mock<IRagService>();
        var recorder = new BlockingRecorder();
        var backend = new VectorMemoryBackend(VectorStoreMocks.WithCollections().Object, rag.Object, 8, budgetGate: recorder);

        var deferred = await Assert.ThrowsAsync<Lari.AI.Runtime.Memory.Vector.MemoryVectorWriteDeferredException>(() => backend.SaveAsync(Memory(), Ct));

        Assert.Equal(Lari.AI.Runtime.Memory.Vector.MemoryVectorWriteDeferredException.BudgetBlocked, deferred.Reason);
        Assert.Equal([EmbeddingUsagePurpose.MemoryWrite], recorder.Asked);
        rag.Verify(service => service.IngestAsync(It.IsAny<string>(), It.IsAny<IEnumerable<RagDocument>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AUsedUpBudgetSkipsTheEmbeddingOfAMemorySearch()
    {
        var rag = new Mock<IRagService>();
        var recorder = new BlockingRecorder();
        var backend = new VectorMemoryBackend(VectorStoreMocks.WithCollections().Object, rag.Object, 8, budgetGate: recorder);

        var results = await backend.SearchAsync("t1", "u1", "email preference", null, 5, Ct);

        Assert.Empty(results);
        Assert.Equal([EmbeddingUsagePurpose.MemorySearch], recorder.Asked);
        rag.Verify(service => service.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
