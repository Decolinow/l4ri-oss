using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>The RAG, memory, sign-in, tool and run metrics, with their closed vocabularies and caps.</summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class RunRagMemoryMetricsTests
{
    private sealed record Sample(string Name, double Value, Dictionary<string, string> Tags);

    private static MeterListener Listen(List<Sample> into, Meter? only = null)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (only is null ? instrument.Meter.Name == LariDiagnostics.ServiceName : ReferenceEquals(instrument.Meter, only))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, string>();
            foreach (var tag in tags) map[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            lock (into) into.Add(new Sample(instrument.Name, value, map));
        }

        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        return listener;
    }

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    // ---- the documents gauge ----

    [Fact]
    public async Task TheDocumentsGaugeReportsNothingUntilTheFirstCount_ThenAllSixSeriesFromTheCache()
    {
        using var meter = new Meter("rag-documents-test-" + Guid.NewGuid());
        var reads = 0;
        var clock = new FakeTime(new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero));
        using var metrics = new RagDocumentMetrics(
            _ =>
            {
                reads++;
                return ValueTask.FromResult<IReadOnlyList<RagDocumentCount>>(
                [
                    new RagDocumentCount(RagDocumentStatus.Ready, false, 40),
                    new RagDocumentCount(RagDocumentStatus.Ready, true, 3),
                    new RagDocumentCount(RagDocumentStatus.Processing, false, 2),
                    new RagDocumentCount(RagDocumentStatus.Failed, false, 5),
                    new RagDocumentCount(RagDocumentStatus.Deleting, false, 9),
                ]);
            },
            clock,
            meter);

        var before = new List<Sample>();
        using (var listener = Listen(before, meter)) listener.RecordObservableInstruments();
        Assert.Empty(before);

        await metrics.RefreshAsync();
        var seen = new List<Sample>();
        using (var listener = Listen(seen, meter)) listener.RecordObservableInstruments();

        Assert.Equal(6, seen.Count);
        Assert.Equal(40, seen.Single(s => s.Tags["status"] == "ready" && s.Tags["warning"] == "none").Value);
        Assert.Equal(3, seen.Single(s => s.Tags["status"] == "ready" && s.Tags["warning"] == "graph_incomplete").Value);
        Assert.Equal(2, seen.Single(s => s.Tags["status"] == "processing" && s.Tags["warning"] == "none").Value);
        Assert.Equal(5, seen.Single(s => s.Tags["status"] == "failed" && s.Tags["warning"] == "none").Value);
        Assert.All(seen, s => Assert.Equal(["status", "warning"], s.Tags.Keys.Order().ToArray()));
        Assert.DoesNotContain(seen, s => s.Tags["status"] == "deleting");
        // Scrapes inside the cache time never read the catalog again.
        var callsAfterFirst = reads;
        using (var listener = Listen([], meter)) { listener.RecordObservableInstruments(); listener.RecordObservableInstruments(); }
        Assert.Equal(callsAfterFirst, reads);
    }

    [Fact]
    public async Task AFailedCatalogReadKeepsThePreviousFigureAndNeverThrowsIntoTheScrape()
    {
        using var meter = new Meter("rag-documents-test-" + Guid.NewGuid());
        var fail = false;
        using var metrics = new RagDocumentMetrics(
            _ => fail
                ? throw new InvalidOperationException("catalog down")
                : ValueTask.FromResult<IReadOnlyList<RagDocumentCount>>([new RagDocumentCount(RagDocumentStatus.Ready, false, 7)]),
            new FakeTime(DateTimeOffset.UnixEpoch.AddYears(60)),
            meter);
        await metrics.RefreshAsync();
        fail = true;
        await metrics.RefreshAsync();

        var seen = new List<Sample>();
        using (var listener = Listen(seen, meter)) listener.RecordObservableInstruments();

        Assert.Equal(7, seen.Single(s => s.Tags["status"] == "ready" && s.Tags["warning"] == "none").Value);
    }

    // ---- run gauges ----

    [Fact]
    public async Task TheRunGaugesReportTheCachedCountsByState_AndTheApprovalsWaiting()
    {
        using var meter = new Meter("run-activity-test-" + Guid.NewGuid());
        using var metrics = new RunActivityMetrics(
            _ => ValueTask.FromResult<RunActivityCounts?>(new RunActivityCounts(1, 2, 30, 4, 3) { WaitingForInput = 5 }),
            new FakeTime(DateTimeOffset.UnixEpoch.AddYears(60)),
            meter);
        var before = new List<Sample>();
        using (var listener = Listen(before, meter)) listener.RecordObservableInstruments();
        Assert.Empty(before);

        await metrics.RefreshAsync();
        var seen = new List<Sample>();
        using (var listener = Listen(seen, meter)) listener.RecordObservableInstruments();

        var active = seen.Where(s => s.Name == "lari.runs.active").ToList();
        Assert.Equal(["created", "queued", "running", "waitingforapproval", "waitingforinput"], active.Select(s => s.Tags["state"]).ToArray());
        Assert.Equal([1d, 2d, 30d, 4d, 5d], active.Select(s => s.Value).ToArray());
        Assert.Equal(3, seen.Single(s => s.Name == "lari.approval.pending").Value);
        Assert.Empty(seen.Single(s => s.Name == "lari.approval.pending").Tags);
    }

    [Fact]
    public async Task AStoreThatCannotCountLeavesTheRunGaugesEmpty()
    {
        using var meter = new Meter("run-activity-test-" + Guid.NewGuid());
        using var metrics = new RunActivityMetrics(_ => ValueTask.FromResult<RunActivityCounts?>(null), TimeProvider.System, meter);
        await metrics.RefreshAsync();

        var seen = new List<Sample>();
        using (var listener = Listen(seen, meter)) listener.RecordObservableInstruments();

        Assert.Empty(seen);
    }

    [Fact]
    public async Task TheInMemoryRunStoreCountsUnfinishedRunsOfAllTenants()
    {
        var store = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunStore();

        var counts = await store.CountActivityAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(counts);
        Assert.Equal(0, counts.Running);
        Assert.Equal(0, counts.PendingApprovals);
    }

    // ---- failure reasons, tool duration, delegation depth ----

    [Theory]
    [InlineData(AgentRunState.TimedOut, AgentRunEventType.RunFailed, null, null, "timeout")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.BudgetExceeded, null, null, "budget_exceeded")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, null, "provider_not_configured", "provider_not_configured")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, null, "empty_model_response", "provider_error")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, null, "iteration_limit", "other")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, null, null, "other")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, "tool_error", null, "tool_error")]
    [InlineData(AgentRunState.Failed, AgentRunEventType.RunFailed, "not in the vocabulary", null, "other")]
    public void AFailedRunIsClassifiedIntoTheClosedVocabulary(AgentRunState state, AgentRunEventType type, string? explicitReason, string? code, string expected)
    {
        object? data = code is null ? null : new { reason = code };

        var reason = RunFailureReasons.Classify(state, type, explicitReason, data);

        Assert.Equal(expected, reason);
        Assert.Contains(reason, RunFailureReasons.All);
    }

    [Theory]
    [InlineData(AgentRunState.Completed)]
    [InlineData(AgentRunState.Cancelled)]
    [InlineData(AgentRunState.WaitingForApproval)]
    public void ARunThatDidNotFailHasNoFailureReason(AgentRunState state)
        => Assert.Null(RunFailureReasons.Classify(state, AgentRunEventType.RunCompleted, null, null));

    [Fact]
    public void AnExceptionIsClassifiedByItsErrorCategory()
    {
        Assert.Equal("budget_exceeded", RunFailureReasons.FromException(new LariException(LariErrorCategory.BudgetExceeded, "x")));
        Assert.Equal("provider_error", RunFailureReasons.FromException(new LariException(LariErrorCategory.ProviderQuotaExceeded, "x")));
        Assert.Equal("provider_error", RunFailureReasons.FromException(new LariException(LariErrorCategory.ContentFiltered, "x")));
        Assert.Equal("provider_error", RunFailureReasons.FromException(new LariException(LariErrorCategory.RateLimited, "x")));
        Assert.Equal("tool_error", RunFailureReasons.FromException(new LariException(LariErrorCategory.ToolFailed, "x")));
        Assert.Equal("timeout", RunFailureReasons.FromException(new LariException(LariErrorCategory.ToolTimedOut, "x")));
        Assert.Equal("other", RunFailureReasons.FromException(new InvalidOperationException("secret provider text")));
    }

    [Fact]
    public void ToolDurationCarriesTheCappedToolAndTheOutcome_AndARefusedCallHasNoDuration()
    {
        var samples = new List<Sample>();
        using var listener = Listen(samples);
        LariDiagnostics.ToolLabels.Reset(); // the cap is process-wide: an earlier test may have filled it, and a new name would fold to "other"
        var tool = "gd14-tool-" + Guid.NewGuid().ToString("N");

        LariDiagnostics.RecordToolInvocation(tool, LariDiagnostics.ToolOutcomeOk, TimeSpan.FromMilliseconds(250));
        LariDiagnostics.RecordToolInvocation(tool, LariDiagnostics.ToolOutcomeDenied);

        List<Sample> mine;
        lock (samples) mine = samples.Where(s => s.Tags.TryGetValue("tool", out var t) && t.StartsWith("gd14-tool-", StringComparison.Ordinal)).ToList();
        var duration = Assert.Single(mine, s => s.Name == "lari.tool.duration");
        Assert.Equal(0.25, duration.Value, 6);
        Assert.Equal("ok", duration.Tags["outcome"]);
        Assert.Equal(2, mine.Count(s => s.Name == "lari.tool.invocations"));
    }

    [Fact]
    public void TheToolLabelOfTheDurationIsCappedLikeTheInvocationCounter()
    {
        var samples = new List<Sample>();
        using var listener = Listen(samples);
        LariDiagnostics.ToolLabels.Reset();
        var prefix = "gd14-cap-" + Guid.NewGuid().ToString("N")[..6] + "-";

        for (var i = 0; i < 250; i++)
        {
            LariDiagnostics.RecordToolInvocation(prefix + i, LariDiagnostics.ToolOutcomeOk, TimeSpan.FromMilliseconds(1));
        }

        List<Sample> durations;
        lock (samples) durations = samples.Where(s => s.Name == "lari.tool.duration").ToList();
        var tools = durations.Select(s => s.Tags["tool"]).Distinct().Where(t => t.StartsWith(prefix, StringComparison.Ordinal) || t == "other").ToList();
        Assert.True(tools.Count <= 101, $"{tools.Count} distinct tool labels");
        Assert.Contains("other", tools);
    }

    // ---- memory ----

    [Fact]
    public async Task MemoryOperationsAreCountedByOperationAndOutcome_AndSearchesAreTimed()
    {
        var inner = new Mock<IMemoryService>();
        inner.Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        inner.Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        inner.Setup(s => s.DeleteAllForUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);
        var service = new InstrumentedMemoryService(inner.Object);
        var samples = new List<Sample>();
        using var listener = Listen(samples);

        await service.SearchAsync("tenant-secret", "user-secret", "the query text", cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync("tenant-secret", "user-secret", "m1", TestContext.Current.CancellationToken));
        await service.DeleteAllForUserAsync("tenant-secret", "user-secret", TestContext.Current.CancellationToken);

        List<Sample> seen;
        lock (samples) seen = samples.Where(s => s.Name.StartsWith("lari.memory.", StringComparison.Ordinal)).ToList();
        Assert.Contains(seen, s => s.Name == "lari.memory.operations" && s.Tags["operation"] == "search" && s.Tags["outcome"] == "ok");
        Assert.Contains(seen, s => s.Name == "lari.memory.operations" && s.Tags["operation"] == "delete" && s.Tags["outcome"] == "error");
        Assert.Contains(seen, s => s.Name == "lari.memory.operations" && s.Tags["operation"] == "delete" && s.Tags["outcome"] == "ok");
        Assert.Contains(seen, s => s.Name == "lari.memory.search.duration");
        Assert.All(seen, s => Assert.All(s.Tags.Values, v => Assert.DoesNotContain("secret", v, StringComparison.Ordinal)));
        Assert.All(seen, s => Assert.Contains(s.Tags.Keys.Count, new[] { 0, 2 }));
    }

    // ---- sign-in ----

    [Fact]
    public async Task SignInAttemptsAreCountedBySuccessFailedAndLocked_WithoutTheUser()
    {
        var authentication = new PasswordAuthenticationService(new InMemoryUserAccessStore(), new InMemoryAuthenticationSessionStore());
        await authentication.RegisterAsync(
            new RegisterUserCommand("gd13-tenant", "gd13-user@example.com", "Gd13", "CorrectPass!123"),
            cancellationToken: TestContext.Current.CancellationToken);
        var samples = new List<Sample>();
        using var listener = Listen(samples);

        await authentication.AuthenticateAsync("gd13-tenant", "gd13-user@example.com", "CorrectPass!123", TestContext.Current.CancellationToken);
        for (var i = 0; i < 6; i++)
        {
            await authentication.AuthenticateAsync("gd13-tenant", "gd13-user@example.com", "wrong-" + i, TestContext.Current.CancellationToken);
        }

        List<Sample> logins;
        lock (samples) logins = samples.Where(s => s.Name == "lari.auth.login").ToList();
        Assert.Contains(logins, s => s.Tags["outcome"] == "success");
        Assert.Contains(logins, s => s.Tags["outcome"] == "failed");
        Assert.Contains(logins, s => s.Tags["outcome"] == "locked");
        Assert.All(logins, s => Assert.Equal(["outcome"], s.Tags.Keys.ToArray()));
        Assert.All(logins, s => Assert.Contains(s.Tags["outcome"], new[] { "success", "failed", "locked" }));
    }
}
