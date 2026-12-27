using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.BuiltIn;

public sealed class ProblemReportToolsTests
{
    private static ToolInvocationContext Context(string tenant = "tenant-a")
        => new("call-1", ProblemReportTools.ToolName, "{}", AgentRunId.Create(), tenant);

    [Fact]
    public async Task Duplicates_AreGroupedPerTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProblemReportStore();
        var tools = new ProblemReportTools(store, new InMemoryRunStore());

        var answer = await tools.ReportProblem(Context(), "The export tool fails with error 500.", "tool", "export", ct);
        await tools.ReportProblem(Context(), "the EXPORT tool fails with error 503", "tool", "export", ct);
        await tools.ReportProblem(Context("tenant-b"), "The export tool fails with error 500.", "tool", "export", ct);

        Assert.Contains("Nobody reads or answers", answer, StringComparison.Ordinal);
        var group = Assert.Single(await store.ListAsync("tenant-a", 10, ct));
        Assert.Equal(2, group.Count);
        Assert.Equal("export", group.ToolName);
        Assert.Equal(1, Assert.Single(await store.ListAsync("tenant-b", 10, ct)).Count);
    }

    [Fact]
    public async Task ARun_RecordsAtMostThree()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProblemReportStore();
        var tools = new ProblemReportTools(store, new InMemoryRunStore());
        var context = Context();

        for (var i = 0; i < 5; i++)
        {
            await tools.ReportProblem(context, "It is broken.", cancellationToken: ct);
        }

        Assert.Equal(3, Assert.Single(await store.ListAsync("tenant-a", 10, ct)).Count);
    }

    [Fact]
    public async Task ASecret_IsMasked()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProblemReportStore();

        await new ProblemReportTools(store, new InMemoryRunStore()).ReportProblem(
            Context(), "The call with Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123456789 is refused.", cancellationToken: ct);

        var summary = Assert.Single(await store.ListAsync("tenant-a", 10, ct)).Summary;
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyDescription_IsNotRecorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProblemReportStore();

        var answer = await new ProblemReportTools(store, new InMemoryRunStore()).ReportProblem(Context(), "   ", cancellationToken: ct);

        Assert.StartsWith("Nothing was recorded", answer, StringComparison.Ordinal);
        Assert.Empty(await store.ListAsync("tenant-a", 10, ct));
    }
}
