using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Moq;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

internal static class RagCatalogStubs
{
    /// <summary>A catalog that knows every collection id, for tests of routes that first look the collection up.</summary>
    public static IRagCatalogStore WithAnyCollection()
    {
        var catalog = new Mock<IRagCatalogStore>();
        catalog
            .Setup(store => store.GetCollectionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, string tenantId, CancellationToken _) => ValueTask.FromResult<RagCollectionRecord?>(
                new RagCollectionRecord
                {
                    Id = id, TenantId = tenantId, Name = "c", Description = string.Empty, VectorStoreName = "v",
                    EmbeddingDimensions = 2, IsEnabled = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
                }));
        return catalog.Object;
    }
}
