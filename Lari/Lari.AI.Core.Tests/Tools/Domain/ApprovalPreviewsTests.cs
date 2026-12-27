using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public sealed class ApprovalPreviewsTests
{
    private sealed class Source(Func<ApprovalPreview?> read) : IApprovalPreviewSource
    {
        public bool Handles(string toolName) => toolName == "make_video";

        public ValueTask<ApprovalPreview?> ReadAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken) => ValueTask.FromResult(read());
    }

    private static ApprovalPreviewRequest Call(string tool)
        => new(new ToolInvocationContext("c1", tool, "{}", AgentRunId.Create(), "t1"), "u1");

    [Fact]
    public async Task OnlyTheSourceOfTheToolAnswers()
    {
        var sources = new[] { new Source(() => new ApprovalPreview { Subject = "Ana", Version = 2, Lines = ["Oi"] }) };
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(2, (await ApprovalPreviews.ReadAsync(sources, Call("make_video"), ct))!.Version);
        Assert.Null(await ApprovalPreviews.ReadAsync(sources, Call("other"), ct));
    }

    [Fact]
    public async Task ASourceThatFailsShowsNoPreview()
        => Assert.Null(await ApprovalPreviews.ReadAsync(
            [new Source(() => throw new InvalidOperationException("store down"))], Call("make_video"), TestContext.Current.CancellationToken));
}
