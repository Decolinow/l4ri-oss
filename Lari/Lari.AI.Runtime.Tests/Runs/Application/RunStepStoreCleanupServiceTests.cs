using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class RunStepStoreCleanupServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SweepAsync_RemovesStepsCompletedBeforeTheRetention()
    {
        var clock = new SteppingTimeProvider(Start);
        var store = new RecordingStore { Removed = 3 };
        var service = new RunStepStoreCleanupService(
            store, new RunStepStoreCleanupOptions { Retention = TimeSpan.FromDays(7) }, timeProvider: clock);

        var removed = await service.SweepAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, removed);
        Assert.Equal([Start.AddDays(-7)], store.Cutoffs);
    }

    [Fact]
    public async Task TheRetentionDefaultsToSevenDays()
    {
        var options = new RunStepStoreCleanupOptions();
        var clock = new SteppingTimeProvider(Start);
        var store = new RecordingStore();

        await new RunStepStoreCleanupService(store, options, timeProvider: clock).SweepAsync(TestContext.Current.CancellationToken);

        Assert.False(options.Enabled);
        Assert.Equal(TimeSpan.FromDays(7), options.Retention);
        Assert.Equal([Start.AddDays(-7)], store.Cutoffs);
    }

    [Fact]
    public async Task ExecuteAsync_SweepsAtStartAndThenOncePerInterval()
    {
        var clock = new SteppingTimeProvider(Start);
        var store = new RecordingStore();
        var options = new RunStepStoreCleanupOptions { Retention = TimeSpan.FromDays(1), Interval = TimeSpan.FromMinutes(30) };
        using var service = new RunStepStoreCleanupService(store, options, timeProvider: clock);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await store.WaitForSweepsAsync(1);
        Assert.Equal([Start.AddDays(-1)], store.Cutoffs);

        // Nothing happens before the interval has elapsed.
        await clock.AdvanceAsync(TimeSpan.FromMinutes(29));
        Assert.Single(store.Cutoffs);

        await clock.AdvanceAsync(TimeSpan.FromMinutes(1));
        await store.WaitForSweepsAsync(2);
        Assert.Equal([Start.AddDays(-1), Start.AddMinutes(30).AddDays(-1)], store.Cutoffs);

        await clock.AdvanceAsync(TimeSpan.FromMinutes(30));
        await store.WaitForSweepsAsync(3);
        Assert.Equal(3, store.Cutoffs.Count);

        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ExecuteAsync_KeepsSweepingAfterAFailedSweep()
    {
        var clock = new SteppingTimeProvider(Start);
        var store = new RecordingStore { FailNext = true };
        using var service = new RunStepStoreCleanupService(
            store, new RunStepStoreCleanupOptions { Interval = TimeSpan.FromMinutes(10) }, timeProvider: clock);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await store.WaitForSweepsAsync(1);
        await clock.AdvanceAsync(TimeSpan.FromMinutes(10));
        await store.WaitForSweepsAsync(2);

        Assert.Equal(2, store.Cutoffs.Count);
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StopAsync_EndsTheLoopWithoutAnotherSweep()
    {
        var clock = new SteppingTimeProvider(Start);
        var store = new RecordingStore();
        using var service = new RunStepStoreCleanupService(store, new RunStepStoreCleanupOptions(), timeProvider: clock);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await store.WaitForSweepsAsync(1);
        await service.StopAsync(TestContext.Current.CancellationToken);
        await clock.AdvanceAsync(TimeSpan.FromDays(1));

        Assert.Single(store.Cutoffs);
    }

    [Theory]
    [InlineData("0", "60")]
    [InlineData("-1", "60")]
    [InlineData("7", "0")]
    public void Configuration_RejectsNonPositiveValues(string retentionDays, string intervalMinutes)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runs:StepStore:RetentionDays"] = retentionDays,
            ["Runs:StepStore:CleanupIntervalMinutes"] = intervalMinutes
        }).Build();

        var exception = Assert.Throws<InvalidOperationException>(() => RunStepStoreCleanupOptions.FromConfiguration(configuration));

        Assert.Contains("Runs:StepStore", exception.Message);
    }

    [Fact]
    public void Configuration_IsOffByDefaultAndReadsTheOptions()
    {
        var empty = RunStepStoreCleanupOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(empty.Enabled);
        Assert.Equal(TimeSpan.FromDays(7), empty.Retention);
        Assert.Equal(TimeSpan.FromHours(1), empty.Interval);

        var configured = RunStepStoreCleanupOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Runs:StepStore:CleanupEnabled"] = "true",
                ["Runs:StepStore:RetentionDays"] = "2",
                ["Runs:StepStore:CleanupIntervalMinutes"] = "15"
            }).Build());
        Assert.True(configured.Enabled);
        Assert.Equal(TimeSpan.FromDays(2), configured.Retention);
        Assert.Equal(TimeSpan.FromMinutes(15), configured.Interval);
    }

    [Fact]
    public void TheServiceIsRegisteredOnlyWhenCleanupIsEnabled()
    {
        var off = new ServiceCollection();
        off.AddLariAgentExecutionRuntime(new ConfigurationBuilder().Build());
        Assert.DoesNotContain(off, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RunStepStoreCleanupService));

        var on = new ServiceCollection();
        var enabled = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Runs:StepStore:CleanupEnabled"] = "true" }).Build();
        on.AddLariAgentExecutionRuntime(enabled);
        on.AddLariAgentExecutionRuntime(enabled);
        Assert.Single(on, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RunStepStoreCleanupService));
    }

    private sealed class RecordingStore : IRunStepIdempotencyStore
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _waiters = [];

        public List<DateTimeOffset> Cutoffs { get; } = [];

        public int Removed { get; init; }

        public bool FailNext { get; set; }

        public ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Cutoffs.Add(completedBefore);
                foreach (var waiter in _waiters.ToArray())
                {
                    waiter.TrySetResult();
                }
            }

            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("store unavailable");
            }

            return ValueTask.FromResult(Removed);
        }

        public async Task WaitForSweepsAsync(int count)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                TaskCompletionSource waiter;
                lock (_gate)
                {
                    if (Cutoffs.Count >= count) return;
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                }

                await waiter.Task.WaitAsync(timeout.Token);
            }
        }

        public ValueTask<bool> TryBeginAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask CompleteAsync(AgentRunId runId, string stepType, string stepKey, string response, bool isError, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<RunStepIdempotencyRecord?> GetAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>A clock that only moves when the test advances it; delays created from it fire at the advanced time.</summary>
    private sealed class SteppingTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (_gate) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public async Task AdvanceAsync(TimeSpan by)
        {
            // The loop arms its next delay on its own thread; give it the chance to do so before time moves.
            await WaitForArmedTimerAsync();
            List<FakeTimer> due;
            lock (_gate)
            {
                _now += by;
                due = _timers.Where(timer => timer.DueAt is { } at && at <= _now).ToList();
            }

            foreach (var timer in due) timer.Fire();
        }

        private async Task WaitForArmedTimerAsync()
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                lock (_gate)
                {
                    if (_timers.Any(timer => timer.DueAt is not null)) return;
                }

                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

        private DateTimeOffset Now()
        {
            lock (_gate) return _now;
        }

        private void Remove(FakeTimer timer)
        {
            lock (_gate) _timers.Remove(timer);
        }

        private sealed class FakeTimer(SteppingTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.Now() + dueTime;
                return true;
            }

            public void Fire()
            {
                DueAt = null;
                callback(state);
            }

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
