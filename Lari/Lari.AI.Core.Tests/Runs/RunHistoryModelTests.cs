using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Runs;

/// <summary>The rules every run store shares: the name and preview written at creation, the duration, the query and the cursor.</summary>
public sealed class RunHistoryModelTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static AgentRun Run(string tenant = "t", DateTimeOffset? created = null)
        => new(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "input", tenant, created ?? At);

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("  Billing agent  ", "Billing agent")]
    public void TheAgentNameIsTrimmedAndBlankIsNull(string? name, string? expected) => Assert.Equal(expected, RunLabels.ClipAgentName(name));

    [Fact]
    public void TheAgentNameIsCutAtOneHundredAndTwentyCharacters()
        => Assert.Equal(120, RunLabels.ClipAgentName(new string('a', 500))!.Length);

    [Fact]
    public void ThePreviewCollapsesWhiteSpaceAndStopsAtTwoHundredCharacters()
    {
        Assert.Equal("Where is my order 4711?", RunLabels.InputPreviewOf("  Where   is\r\nmy\torder 4711?  "));
        Assert.Null(RunLabels.InputPreviewOf(" \n "));
        Assert.Null(RunLabels.InputPreviewOf(null));
        Assert.Equal(200, RunLabels.InputPreviewOf(string.Join(' ', Enumerable.Repeat("word", 500)))!.Length);
        Assert.Equal(200, RunLabels.InputPreviewOf(new string('x', 2_000_000))!.Length);
    }

    [Fact]
    public void ThePreviewNeverSplitsASurrogatePair()
    {
        var text = new string('a', 199) + "\U0001F600" + "tail";

        var preview = RunLabels.InputPreviewOf(text)!;

        Assert.Equal(199, preview.Length);
        Assert.False(char.IsHighSurrogate(preview[^1]));
    }

    [Fact]
    public void TheDurationRunsFromTheStartOrTheCreationTimeToTheEndAndIsNullWhileRunning()
    {
        Assert.Null(RunLabels.DurationOf(Run()));
        Assert.Equal(TimeSpan.FromSeconds(30), RunLabels.DurationOf(Run() with { CompletedAt = At.AddSeconds(30) }));
        Assert.Equal(TimeSpan.FromSeconds(10), RunLabels.DurationOf(Run() with { StartedAt = At.AddSeconds(20), CompletedAt = At.AddSeconds(30) }));
    }

    [Fact]
    public void AnApprovalCheckpointIsOneThatWaitsForOrHoldsADecision()
    {
        Assert.False(RunLabels.IsApprovalCheckpoint(null));
        Assert.False(RunLabels.IsApprovalCheckpoint(new ToolCallCheckpoint([], [])));
        Assert.True(RunLabels.IsApprovalCheckpoint(new ToolCallCheckpoint([], [], WaitingForApprovalCallId: "c")));
        Assert.True(RunLabels.IsApprovalCheckpoint(new ToolCallCheckpoint([], [], ApprovalGranted: false)));
    }

    [Fact]
    public void ADefaultQueryListsEverythingIncludingChildrenFiftyAtATime()
    {
        var query = new RunSearchQuery("t");

        Assert.True(query.IncludeChildren);
        Assert.Equal(50, query.EffectiveLimit);
        Assert.Equal(RunSearchSort.CreatedDesc, query.Sort);
        Assert.False(query.HasNarrowingFilter);
        Assert.True((query with { OwnerUserId = "u" }).HasNarrowingFilter);
        Assert.True((query with { IncludeChildren = false }).HasNarrowingFilter);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("  a  ")]
    public void ATextShorterThanTwoCharactersIsRefused(string text)
        => Assert.Throws<ArgumentException>(() => new RunSearchQuery("t") { Text = text }.Validate());

    [Fact]
    public void ABlankTextMeansNoTextFilter()
    {
        var query = new RunSearchQuery("t") { Text = "   " };

        query.Validate();
        Assert.Null(query.TextFilter);
    }

    [Fact]
    public void TheRulesMatchEveryFilterTheSameWayForEveryStore()
    {
        var agent = Guid.NewGuid();
        var run = new AgentRun(AgentRunId.Create(), new AgentId(agent), new AgentVersionId(Guid.NewGuid()), AgentRunState.Failed, "x", "t", At)
        {
            UserId = "u", AgentName = "Billing", InputPreview = "Invoice 100%", SessionId = "s", ResolvedChatClientName = "p", ResolvedModelId = "m"
        };
        bool Matches(RunSearchQuery query) => RunSearchRules.Matches(run, query);

        Assert.True(Matches(new RunSearchQuery("t")));
        Assert.False(Matches(new RunSearchQuery("other")));
        Assert.True(Matches(new RunSearchQuery("t") { OwnerUserId = "u", AgentId = agent, AgentName = " Billing ", States = [AgentRunState.Failed], Text = "invoice", SessionId = "s", Provider = "p", Model = "m" }));
        Assert.False(Matches(new RunSearchQuery("t") { AgentName = "billing" }));
        Assert.False(Matches(new RunSearchQuery("t") { Text = "receipt" }));
        Assert.False(Matches(new RunSearchQuery("t") { States = [AgentRunState.Completed] }));
        Assert.True(Matches(new RunSearchQuery("t") { CreatedFrom = At, CreatedTo = At.AddTicks(1) }));
        Assert.False(Matches(new RunSearchQuery("t") { CreatedTo = At }));
        Assert.False(RunSearchRules.Matches(run with { ParentRunId = AgentRunId.Create() }, new RunSearchQuery("t") { IncludeChildren = false }));
    }

    [Fact]
    public void TheCursorSerializesAndParsesBackAndRefusesGarbage()
    {
        var cursor = new RunSearchCursor(RunSearchSort.DurationDesc, At.UtcTicks, Guid.NewGuid(), -1);

        Assert.True(RunSearchCursor.TryParse(cursor.Serialize(), out var parsed));
        Assert.Equal(cursor, parsed);
        foreach (var bad in new[] { null, "", "x", "1|2|3", "9|1|00000000000000000000000000000000|0", "0|-1|00000000000000000000000000000000|0", "0|1|not-a-guid|0", new string('1', 200) })
        {
            Assert.False(RunSearchCursor.TryParse(bad, out _));
        }
    }

    [Fact]
    public void ThePreviewLeavesTheAttachmentManifestOut()
    {
        const string manifest = "--- ATTACHED FILES CONTEXT ---\nThe files below are available.\nFile: a.pdf\n--- END OF FILE ---\n";

        Assert.Equal("Summarize it", RunLabels.InputPreviewOf(manifest + "User Message:\nSummarize it"));
        Assert.Null(RunLabels.InputPreviewOf(manifest));
    }

    [Fact]
    public void TheKeysetPredicateIsStrictAndFollowsTheOrder()
    {
        var first = Run(created: At);
        var second = Run(created: At.AddMinutes(-1));
        var cursor = RunSearchCursor.After(first, RunSearchSort.CreatedDesc);

        Assert.False(RunSearchRules.IsAfter(first, cursor));
        Assert.True(RunSearchRules.IsAfter(second, cursor));
        var ascending = RunSearchCursor.After(second, RunSearchSort.CreatedAsc);
        Assert.False(RunSearchRules.IsAfter(second, ascending));
        Assert.True(RunSearchRules.IsAfter(first, ascending));
    }

}
