using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Lari.AI.Runtime.Tests.BackgroundActions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>
/// The approval and background action metrics. A MeterListener collects what the notifier (the one place every state change of a
/// background action goes through) records, and each metric has a cardinality cap: its labels are exactly the declared one, from a fixed
/// vocabulary. The meter is process-wide, so these tests run in the telemetry collection.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class ApprovalAndBackgroundMetricsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Instruments =
    [
        "lari.approval.requests", "lari.approval.wait_duration", "lari.background.actions", "lari.background.actions.oldest_pending_age"
    ];

    private static readonly string[] ApprovalOutcomes = ["requested", "approved", "rejected", "expired"];
    private static readonly string[] WaitOutcomes = ["approved", "rejected", "expired"];
    private static readonly string[] BackgroundStates = ["requested", "approved", "rejected", "cancelled", "expired", "succeeded", "failed"];

    private static BackgroundHarness Harness()
    {
        var harness = new BackgroundHarness();
        harness.AddTool("send_email");
        harness.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: false);
        return harness;
    }

    [Fact]
    public async Task AnApprovedAction_CountsRequestedApprovedAndSucceeded_AndRecordsTheWaitInSeconds()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(125));

        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", Ct);
        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "requested"));
        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "approved"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "requested"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "approved"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "succeeded"));
        var wait = Assert.Single(recorder.Of("lari.approval.wait_duration"));
        Assert.Equal("approved", wait.Tags["outcome"]);
        Assert.Equal(125, wait.Value, precision: 3);
    }

    [Fact]
    public async Task ARejectedAction_CountsRejected_WithItsWait()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(5));

        await h.Service.RejectAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", "no", Ct);

        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "rejected"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "rejected"));
        var wait = Assert.Single(recorder.Of("lari.approval.wait_duration"));
        Assert.Equal("rejected", wait.Tags["outcome"]);
        Assert.Equal(300, wait.Value, precision: 3);
    }

    [Fact]
    public async Task AnActionThatExpiresWithoutADecision_CountsExpired_WithTheTimeItWaited()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        await h.RequestAsync();
        h.Clock.Advance(h.Options.PendingExpiry + TimeSpan.FromHours(1));

        await h.Executor.SweepAsync(Ct);

        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "expired"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "expired"));
        var wait = Assert.Single(recorder.Of("lari.approval.wait_duration"));
        Assert.Equal("expired", wait.Tags["outcome"]);
        Assert.Equal((h.Options.PendingExpiry + TimeSpan.FromHours(1)).TotalSeconds, wait.Value, precision: 3);
    }

    [Fact]
    public async Task AToolThatNeedsNoApproval_CountsRequestedAndRunButNoApprovalOutcome()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        await h.RequestAsync("lookup", """{"to":"x"}""");

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "requested"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "succeeded"));
        Assert.Empty(recorder.Of("lari.approval.requests"));
        Assert.Empty(recorder.Of("lari.approval.wait_duration"));
    }

    [Fact]
    public async Task AFailedAndACancelledAction_CountTheirOwnStates_AndCancellingIsNotAnApprovalOutcome()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        h.Invoker.Handlers["send_email"] = (_, _) => throw new InvalidOperationException("smtp down");
        await h.RequestApprovedAsync();
        await h.Executor.ProcessAvailableAsync(Ct);
        var (toCancel, _) = await h.RequestAsync();

        await h.Service.CancelAsync(BackgroundHarness.Tenant, toCancel.Id, "approver-1", null, Ct);

        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "failed"));
        Assert.Equal(1, recorder.Count("lari.background.actions", "state", "cancelled"));
        // Two requests and one approval were counted; the cancellation adds no approval outcome.
        Assert.Equal(2, recorder.Count("lari.approval.requests", "outcome", "requested"));
        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "approved"));
        Assert.Equal(0, recorder.Count("lari.approval.requests", "outcome", "rejected"));
        Assert.Equal(0, recorder.Count("lari.approval.requests", "outcome", "expired"));
    }

    [Fact]
    public async Task EveryApprovalAndBackgroundMeasurement_CarriesOnlyItsFixedLabel()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        var (a, _) = await h.RequestAsync();
        var (b, _) = await h.RequestAsync();
        var (c, _) = await h.RequestAsync();
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, a.Id, "approver-1", Ct);
        await h.Service.RejectAsync(BackgroundHarness.Tenant, b.Id, "approver-1", "no", Ct);
        await h.Service.CancelAsync(BackgroundHarness.Tenant, c.Id, "approver-1", null, Ct);
        await h.Executor.ProcessAvailableAsync(Ct);

        recorder.AssertWithinVocabulary("lari.approval.requests", "outcome", ApprovalOutcomes);
        recorder.AssertWithinVocabulary("lari.approval.wait_duration", "outcome", WaitOutcomes);
        recorder.AssertWithinVocabulary("lari.background.actions", "state", BackgroundStates);
        Assert.NotEmpty(recorder.Of("lari.approval.requests"));
        Assert.NotEmpty(recorder.Of("lari.background.actions"));
    }

    [Fact]
    public async Task TheOldestPendingAgeGauge_ReadsTheStoreOnTheSweep_AndFallsToZeroWhenNothingWaits()
    {
        using var recorder = new MetricRecorder(Instruments);
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        await h.Executor.SweepAsync(Ct);

        recorder.Observe();

        // The harness clock starts in the past; the gauge measures against the real clock, so the age is the distance from the start.
        var age = Assert.Single(recorder.Of("lari.background.actions.oldest_pending_age")).Value;
        Assert.Equal((DateTimeOffset.UtcNow - BackgroundHarness.Start).TotalSeconds, age, tolerance: 30);
        Assert.DoesNotContain(recorder.Of("lari.background.actions.oldest_pending_age"), m => m.Tags.Count > 0);

        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", Ct);
        await h.Executor.SweepAsync(Ct);
        using var after = new MetricRecorder(Instruments);
        after.Observe();

        Assert.Equal(0, Assert.Single(after.Of("lari.background.actions.oldest_pending_age")).Value);
    }
}
