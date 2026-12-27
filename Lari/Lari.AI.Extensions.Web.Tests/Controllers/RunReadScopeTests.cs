using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Another person's run is read only when the host rules reach every call its history names.</summary>
public sealed class RunReadScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A reader without finance access: no financial_ call, and nothing whose calls cannot be told.
    private sealed class NoFinance : IApprovalAccessCheck
    {
        public ValueTask<bool> MayApproveAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(!request.Context.ToolName.StartsWith("financial_", StringComparison.Ordinal)
                && request.Context.Arguments != ApprovalAccess.UnknownHistory);
    }

    private static ClaimsPrincipal User(string id)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test"));

    private static async Task<bool> MayAsync(string reader, string? toolName)
    {
        var run = new AgentRun(AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "x", "t1",
            DateTimeOffset.UnixEpoch) { UserId = "owner" };
        var events = new Mock<IAgentRunEventStore>();
        IReadOnlyList<AgentRunEvent> recorded = toolName is null
            ? []
            : [new AgentRunEvent(AgentRunEventType.ToolCallCompleted, "done", DateTimeOffset.UnixEpoch)
                { RunId = run.Id, TenantId = "t1", Data = new { toolCallId = "c1", toolName } }];
        events.Setup(e => e.GetByRunAsync("t1", run.Id, 0L, It.IsAny<CancellationToken>())).ReturnsAsync(recorded);
        return await ApproverAccess.MayShowRunAsync([new NoFinance()], User(reader), run, events.Object, Ct);
    }

    [Theory]
    [InlineData("other", "financial_list_payables", false)]
    [InlineData("other", null, false)]
    [InlineData("other", "web_search", true)]
    [InlineData("owner", "financial_list_payables", true)]
    public async Task APastCallOutOfReachHidesTheRun(string reader, string? toolName, bool may)
        => Assert.Equal(may, await MayAsync(reader, toolName));
}
