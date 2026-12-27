using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The default metadata-filtered search of a management service that has none of its own.</summary>
public sealed class RagSearchByMetadataTests
{
    [Fact]
    public async Task OnlyResultsWithTheMetadataValuesAreReturned_UpToTheLimit()
    {
        var service = new Mock<IRagManagementService> { CallBase = true };
        service.Setup(s => s.SearchCollectionAsync("c", "t", "q", 8, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Hit("a", "other"), Hit("b", "wanted"), Hit("c", "wanted"), Hit("d", "wanted")]);

        var found = await service.Object.SearchCollectionByMetadataAsync(
            "c", "t", "q", new Dictionary<string, string> { [RagMetadataKeys.Description] = "wanted" }, 2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["b", "c"], found.Select(result => result.Content));
    }

    private static RagQueryResult Hit(string content, string description)
        => new(content, 1, new Dictionary<string, object> { [RagMetadataKeys.Description] = description });
}
