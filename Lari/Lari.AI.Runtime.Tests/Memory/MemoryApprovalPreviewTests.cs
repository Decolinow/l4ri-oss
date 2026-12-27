using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Memory.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory;

public sealed class MemoryApprovalPreviewTests
{
    private static ApprovalPreviewRequest Request(string reader)
        => new(new ToolInvocationContext("c1", "delete_memory", """{"memoryId":"m1"}""", AgentRunId.Create(), "t") { UserId = reader }, "ana");

    [Fact]
    public async Task TheOwnerReadsTheMemoryThatWouldBeForgotten()
    {
        var memories = new Mock<IMemoryService>();
        memories.Setup(service => service.GetAsync("t", "ana", "m1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserMemory("m1", "Likes short answers", "t", "ana", "s", "r", "preference", 3, "asked", DateTimeOffset.UnixEpoch));
        var preview = new MemoryApprovalPreview(memories.Object);

        var read = await preview.ReadAsync(Request("ana"), TestContext.Current.CancellationToken);

        Assert.Equal(["Likes short answers"], read?.Lines);
        Assert.Null(await preview.ReadAsync(Request("admin"), TestContext.Current.CancellationToken));
    }
}
