using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// A running background tool can say how far it is: the figure is stored on the action and published as a run event (at most one per
/// minimum interval), the model reads it with get_background_action, and a report outside a background call does nothing.
/// </summary>
public class BackgroundActionProgressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BackgroundHarness Harness(TimeSpan? interval = null)
    {
        var harness = new BackgroundHarness(options => options.ProgressMinInterval = interval ?? TimeSpan.FromSeconds(1));
        harness.AddTool("render_video");
        return harness;
    }

    // ---------- the record ----------

    private static BackgroundAction Running()
    {
        var now = DateTimeOffset.UtcNow;
        var queued = new BackgroundAction("a1", "t", "u", Guid.NewGuid(), Guid.NewGuid(), "c1", "tool", ToolRisk.ReadOnly,
            BackgroundActionStatus.Approved, now, now.AddHours(1), "k");
        return queued.Claim("exec", TimeSpan.FromMinutes(1), now);
    }

    [Fact]
    public void ReportProgress_ClampsThePercentCleansAndCutsTheMessage_AndKeepsWhatWasNotReported()
    {
        var now = DateTimeOffset.UtcNow;

        var first = Running().ReportProgress(250, "Encoding\u0007 frames", now);
        var second = first.ReportProgress(40, "   ", now.AddSeconds(2));
        var third = second.ReportProgress(null, new string('x', 500), now.AddSeconds(4));
        var negative = third.ReportProgress(-5, null, now.AddSeconds(6));

        Assert.Equal(100, first.ProgressPercent);
        Assert.Equal("Encoding frames", first.ProgressMessage);
        Assert.Equal(40, second.ProgressPercent);
        Assert.Equal("Encoding frames", second.ProgressMessage);
        Assert.Equal(40, third.ProgressPercent);
        Assert.Equal(BackgroundActionProgress.MaxMessageLength, third.ProgressMessage!.Length);
        Assert.Equal(0, negative.ProgressPercent);
        Assert.Equal(now.AddSeconds(6), negative.ProgressAt);
    }

    [Fact]
    public void ReportProgress_IsRefusedUnlessTheActionIsRunning()
    {
        var running = Running();
        var done = running.Succeed("ok", false, null, DateTimeOffset.UtcNow, TimeSpan.FromHours(1));

        Assert.Throws<InvalidBackgroundActionTransitionException>(() => done.ReportProgress(50, null, DateTimeOffset.UtcNow));
    }

    // ---------- the scope ----------

    [Fact]
    public async Task Report_OutsideABackgroundCall_DoesNothing()
    {
        Assert.False(BackgroundActionProgress.IsActive);

        await BackgroundActionProgress.ReportAsync(50, "step");
    }

    [Fact]
    public async Task Scope_RestoresThePreviousSinkWhenDisposed()
    {
        var calls = new List<string>();
        using (BackgroundActionProgress.Begin((_, message) => { calls.Add("outer:" + message); return ValueTask.CompletedTask; }))
        {
            using (BackgroundActionProgress.Begin((_, message) => { calls.Add("inner:" + message); return ValueTask.CompletedTask; }))
                await BackgroundActionProgress.ReportAsync(1, "a");
            await BackgroundActionProgress.ReportAsync(1, "b");
        }

        await BackgroundActionProgress.ReportAsync(1, "c");

        Assert.Equal(["inner:a", "outer:b"], calls);
    }

    // ---------- the executor ----------

    [Fact]
    public async Task AToolThatReports_LeavesTheLastProgressOnTheActionAndAnEventPerStoredReport()
    {
        var h = Harness();
        var seenWhileRunning = new List<BackgroundAction>();
        string actionId = string.Empty;
        h.Invoker.Handlers["render_video"] = async (ctx, _) =>
        {
            await BackgroundActionProgress.ReportAsync(10, "Writing the script");
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            await BackgroundActionProgress.ReportAsync(60, "Rendering frames");
            seenWhileRunning.Add((await h.Store.GetAsync(BackgroundHarness.Tenant, actionId))!);
            return new ToolInvocationResult(ctx.ToolUseId, "video ready");
        };
        var action = await h.RequestApprovedAsync("render_video");
        actionId = action.Id;

        await h.Executor.ProcessAvailableAsync(Ct);

        var running = Assert.Single(seenWhileRunning);
        Assert.Equal(BackgroundActionStatus.Running, running.Status);
        Assert.Equal(60, running.ProgressPercent);
        Assert.Equal("Rendering frames", running.ProgressMessage);
        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal(60, done.ProgressPercent);
        var events = (await h.EventsOfAsync(action.RunId)).Where(e => e.Type == AgentRunEventType.BackgroundActionProgress).ToList();
        Assert.Equal(2, events.Count);
        Assert.Contains("\"percent\":60", System.Text.Json.JsonSerializer.Serialize(events[1].Data));
    }

    [Fact]
    public async Task ReportsCloserThanTheMinimumIntervalAreDropped()
    {
        var h = Harness(TimeSpan.FromSeconds(5));
        h.Invoker.Handlers["render_video"] = async (ctx, _) =>
        {
            await BackgroundActionProgress.ReportAsync(10, "one");
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await BackgroundActionProgress.ReportAsync(20, "two");
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            await BackgroundActionProgress.ReportAsync(30, "three");
            return new ToolInvocationResult(ctx.ToolUseId, "ok");
        };
        var action = await h.RequestApprovedAsync("render_video");

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(30, done.ProgressPercent);
        Assert.Equal("three", done.ProgressMessage);
        Assert.Equal(2, (await h.EventsOfAsync(action.RunId)).Count(e => e.Type == AgentRunEventType.BackgroundActionProgress));
    }

    [Fact]
    public async Task ASecretInAMessageIsRedactedBeforeItIsStored()
    {
        var h = Harness();
        h.Invoker.Handlers["render_video"] = async (ctx, _) =>
        {
            await BackgroundActionProgress.ReportAsync(5, "calling with Authorization: Bearer sk-abcdefghijklmnopqrstuvwxyz0123456789");
            return new ToolInvocationResult(ctx.ToolUseId, "ok");
        };
        var action = await h.RequestApprovedAsync("render_video");

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz0123456789", (await h.ReloadAsync(action)).ProgressMessage);
    }

    [Fact]
    public async Task AToolThatNeverReports_LeavesNoProgressAndPublishesNoProgressEvent()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync("render_video");

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Null(done.ProgressPercent);
        Assert.Null(done.ProgressMessage);
        Assert.DoesNotContain(await h.EventsOfAsync(action.RunId), e => e.Type == AgentRunEventType.BackgroundActionProgress);
    }
}
