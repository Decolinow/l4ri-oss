using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Conversations.Publishing;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Publishing;

public sealed class SessionProgressTrackerTests
{
    private readonly ManualClock _clock = new();
    private readonly SessionProgressTracker _tracker;
    private readonly Guid _session = Guid.NewGuid();

    public SessionProgressTrackerTests() => _tracker = new SessionProgressTracker(_clock);

    [Fact]
    public void Set_KeepsTheNewestReportPerJobWithIncreasingRevisions()
    {
        var first = _tracker.Set("t", _session, new MediaJobProgress("job-1", "voice", 10));
        var second = _tracker.Set("t", _session, new MediaJobProgress("job-1", "lipsync", 50));
        var other = _tracker.Set("t", _session, new MediaJobProgress("job-2", "intake"));

        Assert.True(second.Revision > first.Revision);
        Assert.True(other.Revision > second.Revision);
        var snapshot = _tracker.Snapshot("t", _session);
        Assert.Equal(["lipsync", "intake"], snapshot.Select(update => update.Progress.Stage));
    }

    [Fact]
    public void EveryReportCarriesTheTimeItWasPublished_AndTheSnapshotKeepsIt()
    {
        var first = _tracker.Set("t", _session, new MediaJobProgress("job-1", "voice"));
        _clock.Advance(TimeSpan.FromMinutes(7));
        var second = _tracker.Set("t", _session, new MediaJobProgress("job-2", "intake"));
        _clock.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(first.At + TimeSpan.FromMinutes(7), second.At);
        Assert.Equal([first.At, second.At], _tracker.Snapshot("t", _session).Select(update => update.At));
    }

    [Fact]
    public void Snapshot_IsScopedToTheTenantAndTheSession()
    {
        _tracker.Set("t", _session, new MediaJobProgress("job-1", "voice"));

        Assert.Empty(_tracker.Snapshot("other", _session));
        Assert.Empty(_tracker.Snapshot("t", Guid.NewGuid()));
    }

    [Fact]
    public void ARunningJobEndsAfterTheIdleLifetimeAndATerminalOneAfterTheShortOne()
    {
        _tracker.Set("t", _session, new MediaJobProgress("running", "voice"));
        _tracker.Set("t", _session, new MediaJobProgress("failed", "voice", null, "no GPU", MediaJobStates.Failed));

        _clock.Advance(SessionProgressTracker.TerminalLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(["running"], _tracker.Snapshot("t", _session).Select(update => update.Progress.JobId));

        _clock.Advance(SessionProgressTracker.IdleLifetime);
        Assert.Empty(_tracker.Snapshot("t", _session));
    }

    [Fact]
    public void ANewReportRestartsTheLifetime()
    {
        _tracker.Set("t", _session, new MediaJobProgress("job-1", "voice"));
        _clock.Advance(SessionProgressTracker.IdleLifetime - TimeSpan.FromMinutes(1));
        _tracker.Set("t", _session, new MediaJobProgress("job-1", "lipsync"));
        _clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Single(_tracker.Snapshot("t", _session));
    }

    [Fact]
    public void ASessionKeepsAtMostTheNewestJobs()
    {
        for (var index = 0; index < SessionProgressTracker.MaxJobsPerSession + 5; index++)
        {
            _tracker.Set("t", _session, new MediaJobProgress($"job-{index}", "voice"));
        }

        var snapshot = _tracker.Snapshot("t", _session);
        Assert.Equal(SessionProgressTracker.MaxJobsPerSession, snapshot.Count);
        Assert.DoesNotContain(snapshot, update => update.Progress.JobId == "job-0");
        Assert.Contains(snapshot, update => update.Progress.JobId == $"job-{SessionProgressTracker.MaxJobsPerSession + 4}");
    }

    [Fact]
    public void Remove_DropsOneJob()
    {
        _tracker.Set("t", _session, new MediaJobProgress("job-1", "voice"));
        _tracker.Remove("t", _session, "job-1");
        _tracker.Remove("t", _session, "missing");

        Assert.Empty(_tracker.Snapshot("t", _session));
    }

    [Fact]
    public async Task ASharedStoreThatDoesNotAnswerNeverStopsTheTracker()
    {
        var tracker = new SessionProgressTracker(_clock, new BrokenStore());

        var update = await tracker.SetAsync("t", _session, new MediaJobProgress("job-1", "voice", 10), TestContext.Current.CancellationToken);

        Assert.Equal(update, Assert.Single(await tracker.SnapshotAsync("t", _session, TestContext.Current.CancellationToken)));
        await tracker.RemoveAsync("t", _session, "job-1", TestContext.Current.CancellationToken);
        Assert.Empty(await tracker.SnapshotAsync("t", _session, TestContext.Current.CancellationToken));
    }

    private sealed class BrokenStore : ISessionProgressStore
    {
        public ValueTask SetAsync(string tenantId, Guid sessionId, MediaJobProgressUpdate update, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("down");

        public ValueTask<IReadOnlyList<MediaJobProgressUpdate>> ListAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("down");

        public ValueTask RemoveAsync(string tenantId, Guid sessionId, string jobId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("down");
    }
}
