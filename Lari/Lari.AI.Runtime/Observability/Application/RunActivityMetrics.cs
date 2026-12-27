using System.Diagnostics.Metrics;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// The gauges <c>lari.runs.active{state}</c> (runs that are not finished, by state: created, queued, running, waitingforapproval, waitingforinput)
/// and <c>lari.approval.pending</c> (runs that wait for a tool-call decision). They count the run store for the whole
/// installation and cache the figure for 15 seconds, so the load on the store does not depend on the scrape interval; every replica reports the
/// same shared figure, and the panels take the max. Nothing is reported until the first count succeeded. No tenant, user or run is ever
/// a label.
/// </summary>
public sealed class RunActivityMetrics : IHostedService, IDisposable
{
    internal static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(15);

    private readonly CachedPoll<RunActivityCounts?> _counts;
    private readonly Meter? _ownedMeter;

    /// <summary>Creates the metrics; the clock and meter are optional.</summary>
    public RunActivityMetrics(IServiceScopeFactory scopes, TimeProvider? clock = null, Meter? meter = null)
        : this(
            async cancellationToken =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var runs = scope.ServiceProvider.GetService<IRunStore>();
                return runs is null ? null : await runs.CountActivityAsync(cancellationToken);
            },
            clock ?? TimeProvider.System,
            meter)
    {
    }

    internal RunActivityMetrics(Func<CancellationToken, ValueTask<RunActivityCounts?>> read, TimeProvider clock, Meter? meter = null)
    {
        _counts = new CachedPoll<RunActivityCounts?>(async cancellationToken => await read(cancellationToken), clock, CacheTime);
        var target = meter ?? (_ownedMeter = new Meter(LariDiagnostics.ServiceName));
        target.CreateObservableGauge(
            "lari.runs.active",
            ObserveActive,
            unit: "{run}",
            description: "Runs that are not finished, by state (created, queued, running, waitingforapproval, waitingforinput); counted from the run store and cached for 15 s");
        target.CreateObservableGauge(
            "lari.approval.pending",
            ObservePending,
            unit: "{approval}",
            description: "Runs that wait for a tool-call decision; counted from the run store and cached for 15 s");
    }

    /// <summary>Reads the run store now (tests).</summary>
    internal Task RefreshAsync() => _counts.RefreshAsync();

    private IEnumerable<Measurement<long>> ObserveActive()
    {
        if (!_counts.TryGet(out var counts) || counts is null)
        {
            return [];
        }

        return
        [
            State("created", counts.Created),
            State("queued", counts.Queued),
            State("running", counts.Running),
            State("waitingforapproval", counts.WaitingForApproval),
            State("waitingforinput", counts.WaitingForInput),
        ];

        static Measurement<long> State(string state, long count)
            => new(count, new KeyValuePair<string, object?>("state", state));
    }

    private IEnumerable<Measurement<long>> ObservePending()
        => _counts.TryGet(out var counts) && counts is not null ? [new Measurement<long>(counts.PendingApprovals)] : [];

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose() => _ownedMeter?.Dispose();
}
