using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class VectorMemoryBackendCollectionTests
{
    [Fact]
    public async Task SaveAsync_CreatesEachUserCollectionOnlyOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var vectorStore = new Mock<IVectorStore>();
        var ragService = new Mock<IRagService>();
        ragService
            .Setup(service => service.IngestAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<RagDocument>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var backend = new VectorMemoryBackend(vectorStore.Object, ragService.Object, 1536);

        for (var i = 0; i < 5; i++)
        {
            await backend.SaveAsync(
                Memory("tenant-a", "user-1", $"fact {i}"),
                cancellationToken: cancellationToken);
        }

        var collection = VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1");
        vectorStore.Verify(
            store => store.CreateCollectionAsync(
                collection,
                1536,
                It.IsAny<VectorDistance>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static UserMemory Memory(string tenantId, string userId, string content)
        => new(
            Guid.NewGuid().ToString("N"),
            content,
            tenantId,
            userId,
            "session-1",
            "run-1",
            "general",
            3,
            "reason",
            DateTimeOffset.UtcNow);
}
