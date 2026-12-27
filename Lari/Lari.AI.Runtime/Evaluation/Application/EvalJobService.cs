using System.Collections.Concurrent;
using System.Reflection;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>The state of an eval job.</summary>
public enum EvalJobState
{
    /// <summary>The cases are still running.</summary>
    Running,

    /// <summary>The run finished and the report is ready.</summary>
    Completed,

    /// <summary>The run stopped on an error.</summary>
    Failed,

    /// <summary>The run was cancelled.</summary>
    Cancelled,

    /// <summary>The run stopped early because it reached its cost or time budget; the report holds the cases that ran.</summary>
    BudgetExceeded,

    /// <summary>The run ended and a case got worse than the baseline it was measured against; the report is complete.</summary>
    Regressed,
}

/// <summary>An eval run in progress or just ended, held in memory while it runs and saved to the store at its start and its end.</summary>
public sealed class EvalJob
{
    internal EvalJob(string id, string tenantId, string startedBy, EvalRunOptions options, DateTimeOffset startedAt, string? version)
    {
        Id = id;
        TenantId = tenantId;
        StartedBy = startedBy;
        Rounds = options.Rounds;
        CaseIds = options.CaseIds;
        StartedAt = startedAt;
        Version = version;
        ResumedFromRunId = options.ResumedFromRunId;
        Metadata = new Dictionary<string, string>(options.Metadata);
    }

    /// <summary>The run this one repeats, or <c>null</c>.</summary>
    public string? ResumedFromRunId { get; }

    /// <summary>What the host recorded to compare runs later.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>How far the run has got; <c>null</c> until the first case is planned.</summary>
    public EvalProgress? Progress { get => Volatile.Read(ref _progress); internal set => Volatile.Write(ref _progress, value); }

    private EvalProgress? _progress;

    /// <summary>The verdict against the baseline, when the run had one and ended.</summary>
    public EvalRegressionResult? Regression { get; internal set; }

    /// <summary>The job identifier.</summary>
    public string Id { get; }

    /// <summary>The tenant that started it.</summary>
    public string TenantId { get; }

    /// <summary>The user that started it.</summary>
    public string StartedBy { get; }

    /// <summary>How many rounds it runs.</summary>
    public int Rounds { get; }

    /// <summary>The cases it runs; empty means all.</summary>
    public IReadOnlyList<string> CaseIds { get; }

    /// <summary>When it started.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>The version of the host that ran it.</summary>
    public string? Version { get; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; internal set; }

    /// <summary>Where it stands.</summary>
    public EvalJobState State { get; internal set; } = EvalJobState.Running;

    /// <summary>The report, once it completed.</summary>
    public EvalReport? Report { get; internal set; }

    /// <summary>The report of a sweep, once it completed; a sweep has no <see cref="Report"/>.</summary>
    public EvalMatrixReport? Matrix { get; internal set; }

    /// <summary>Why it failed.</summary>
    public string? Error { get; internal set; }

    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>The job as the store keeps it.</summary>
    public EvalRunRecord ToRecord()
        => new(Id, TenantId, StartedBy, State.ToString(), Rounds, CaseIds, StartedAt, EndedAt, Error, Version, Report, ResumedFromRunId, Metadata.Count == 0 ? null : Metadata, Matrix);
}

/// <summary>Starts, tracks and cancels eval jobs. One job runs at a time for a tenant, because the runs API limits what a user may start.</summary>
public sealed class EvalJobService(TimeProvider clock, IEvalStore store)
{
    private static readonly string? HostVersion = ReadHostVersion();

    private readonly ConcurrentDictionary<string, EvalJob> _jobs = new();
    private readonly object _gate = new();

    /// <summary>Starts a job, or returns <c>null</c> when the tenant already has one running.</summary>
    /// <exception cref="ArgumentException">The options cannot run (see <see cref="EvalRunOptions.Validate"/>) or carry a matrix; nothing starts.</exception>
    public EvalJob? Start(string tenantId, string startedBy, IReadOnlyList<EvalCase> cases, IEvalRunDriver driver, IEvalJudge judge, EvalRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (options.Matrix.Count > 0)
        {
            throw new ArgumentException($"A run with a matrix starts with {nameof(StartMatrix)}.", nameof(options));
        }

        return Launch(tenantId, startedBy, options, driver as IDisposable, async job =>
        {
            job.Report = await new EvalRunner(driver, judge, clock).RunAsync(
                cases, options, job.Cancellation.Token, p => job.Progress = p, partial => job.Report = partial);
            if (options.Baseline is not null)
            {
                job.Regression = EvalRegression.Evaluate(options.Baseline, job.Report, options.MaxPassRateDrop);
            }

            job.State = job.Regression is { Regressed: true }
                ? EvalJobState.Regressed
                : job.Report.BudgetExceeded is null ? EvalJobState.Completed : EvalJobState.BudgetExceeded;
        });
    }

    /// <summary>
    /// Starts a sweep of <see cref="EvalRunOptions.Matrix"/> as a job (see <see cref="EvalRunner.RunMatrixAsync"/>), or returns
    /// <c>null</c> when the tenant already has a job running. <see cref="EvalJob.Progress"/> is that of the cell now running. A sweep
    /// whose every cell failed to get its copy of the agent ends <c>Failed</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The options cannot run as a sweep, or name a baseline (cells are compared with each other); nothing starts.</exception>
    public EvalJob? StartMatrix(string tenantId, string startedBy, IReadOnlyList<EvalCase> cases, IEvalVariantProvider variants, IEvalJudge judge, EvalRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(variants);
        EvalRunner.ValidateMatrix(options);
        if (options.Baseline is not null)
        {
            throw new ArgumentException("A sweep is not measured against a baseline.", nameof(options));
        }

        return Launch(tenantId, startedBy, options, variants as IDisposable, async job =>
        {
            // The runner's own driver is not used in a sweep: each cell brings its own.
            job.Matrix = await new EvalRunner(null!, judge, clock).RunMatrixAsync(
                cases, options, variants, job.Cancellation.Token, (_, p) => job.Progress = p);
            if (job.Matrix.Cells.All(c => c.Error is not null))
            {
                job.Error = job.Matrix.Cells[0].Error;
                job.State = EvalJobState.Failed;
            }
            else
            {
                job.State = job.Matrix.BudgetExceeded is null ? EvalJobState.Completed : EvalJobState.BudgetExceeded;
            }
        });
    }

    private EvalJob? Launch(string tenantId, string startedBy, EvalRunOptions options, IDisposable? owned, Func<EvalJob, Task> run)
    {
        EvalJob job;
        lock (_gate)
        {
            if (_jobs.Values.Any(j => j.TenantId == tenantId && j.State == EvalJobState.Running))
            {
                return null;
            }

            job = new EvalJob(Guid.NewGuid().ToString("N"), tenantId, startedBy, options, clock.GetUtcNow(), HostVersion);
            _jobs[job.Id] = job;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await store.SaveRunAsync(job.ToRecord(), CancellationToken.None);
                await run(job);
            }
            catch (OperationCanceledException)
            {
                job.State = EvalJobState.Cancelled;
            }
            catch (Exception ex)
            {
                job.Error = ex.GetType().Name + ": " + ex.Message;
                job.State = EvalJobState.Failed;
            }
            finally
            {
                job.EndedAt = clock.GetUtcNow();
                LariDiagnostics.EvalJobsCounter.Add(1, new("outcome", EvalJobOutcome(job.State)), new("eval", "true"));
                owned?.Dispose();
                try
                {
                    await store.SaveRunAsync(job.ToRecord(), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    job.Error ??= "The report could not be saved: " + ex.GetType().Name;
                }

                _jobs.TryRemove(job.Id, out _);
                _finished[job.Id] = job;
            }
        });
        return job;
    }

    private readonly ConcurrentDictionary<string, EvalJob> _finished = new();

    /// <summary>Finds a job of the tenant: the one running, or one that ended since the host started.</summary>
    public EvalJob? Find(string tenantId, string id)
        => (_jobs.TryGetValue(id, out var job) || _finished.TryGetValue(id, out job)) && job.TenantId == tenantId ? job : null;

    /// <summary>Reads a run of the tenant, from memory while it runs and from the store after.</summary>
    public async Task<EvalRunRecord?> GetAsync(string tenantId, string id, CancellationToken cancellationToken)
        => Find(tenantId, id) is { State: EvalJobState.Running } running
            ? running.ToRecord()
            : await store.GetRunAsync(tenantId, id, cancellationToken) ?? Find(tenantId, id)?.ToRecord();

    /// <summary>The newest runs of the tenant, the one running first.</summary>
    public async Task<IReadOnlyList<EvalRunRecord>> ListAsync(string tenantId, int limit, CancellationToken cancellationToken)
    {
        var stored = await store.ListRunsAsync(tenantId, limit, cancellationToken);
        var running = _jobs.Values.Where(j => j.TenantId == tenantId && j.State == EvalJobState.Running).Select(j => j.ToRecord());
        return running.Concat(stored.Where(r => !_jobs.ContainsKey(r.Id))).OrderByDescending(r => r.StartedAt).Take(limit).ToList();
    }

    /// <summary>Asks a running job to stop.</summary>
    public bool Cancel(string tenantId, string id)
    {
        var job = Find(tenantId, id);
        if (job is null || job.State != EvalJobState.Running)
        {
            return false;
        }

        job.Cancellation.Cancel();
        return true;
    }

    private static string EvalJobOutcome(EvalJobState state) => state switch
    {
        EvalJobState.Completed => "completed",
        EvalJobState.Cancelled => "cancelled",
        EvalJobState.BudgetExceeded => "budget_exceeded",
        EvalJobState.Regressed => "regressed",
        _ => "failed",
    };

    private static string? ReadHostVersion()
    {
        var tag = Environment.GetEnvironmentVariable("LARI_IMAGE_TAG");
        if (!string.IsNullOrWhiteSpace(tag))
        {
            return tag;
        }

        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return version is null ? null : version.Split('+')[0];
    }
}
