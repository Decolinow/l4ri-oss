using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs;

public sealed class RunDrainServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheStopSignal_RefusesNewRuns_BeforeAnyServiceIsStopped()
    {
        var lifetime = new FakeLifetime();
        var tracker = new RunDrainTracker();
        var service = new RunDrainService(lifetime, new RunDrainOptions(), NullLogger<RunDrainService>.Instance, tracker);
        await service.StartAsync(Ct);

        Assert.False(tracker.IsDraining);
        lifetime.Stop();

        Assert.True(tracker.IsDraining);
    }

    [Fact]
    public async Task Stop_WaitsForTheRunningRunToFinish_WithoutCancellingIt()
    {
        var tracker = new RunDrainTracker();
        var service = new RunDrainService(new FakeLifetime(), new RunDrainOptions { ShutdownDrainSeconds = 30 }, NullLogger<RunDrainService>.Instance, tracker);
        var run = tracker.Enter();
        var finishing = Task.Run(async () =>
        {
            await Task.Delay(300, Ct);
            run.Dispose();
        }, Ct);

        await service.StopAsync(Ct);

        Assert.Equal(0, tracker.Active);
        Assert.False(tracker.ForcedStop.IsCancellationRequested);
        await finishing;
    }

    [Fact]
    public async Task Stop_CancelsTheRunsThatAreLeftWhenTheDrainTimeIsOver()
    {
        var tracker = new RunDrainTracker();
        var service = new RunDrainService(new FakeLifetime(), new RunDrainOptions { ShutdownDrainSeconds = 0 }, NullLogger<RunDrainService>.Instance, tracker);
        var run = tracker.Enter();
        var cancelled = Task.Run(async () =>
        {
            await Task.Delay(Timeout.Infinite, tracker.ForcedStop).ContinueWith(_ => { }, Ct);
            run.Dispose();
        }, Ct);

        await service.StopAsync(Ct);
        await cancelled;

        Assert.True(tracker.ForcedStop.IsCancellationRequested);
        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task Stop_WithNoRunningRun_ReturnsAtOnce()
    {
        var tracker = new RunDrainTracker();
        var service = new RunDrainService(new FakeLifetime(), new RunDrainOptions { ShutdownDrainSeconds = 300 }, NullLogger<RunDrainService>.Instance, tracker);

        await service.StopAsync(Ct);

        Assert.True(tracker.IsDraining);
        Assert.False(tracker.ForcedStop.IsCancellationRequested);
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Stop() => _stopping.Cancel();
    }
}
