using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

public sealed partial class EvalRunner
{
    private sealed record OpenCheck(string CaseId, int Round, int Index, string Rubric, string Input, string Answer);

    private sealed class Cell(EvalMatrixCell cell)
    {
        public EvalMatrixCell Definition { get; } = cell;
        public IEvalVariant? Variant { get; set; }
        public string? Error { get; set; }
        public List<EvalCaseResult> Results { get; } = [];
        public List<string> Skipped { get; } = [];
        public List<OpenCheck> Open { get; } = [];
    }

    // Set only on the runner of one cell: rubric checks are collected instead of judged, so the judge can read them shuffled.
    private List<OpenCheck>? Deferred { get; init; }

    private void Defer(string caseId, int round, EvalCaseContext ctx)
    {
        if (ctx.Turns.LastOrDefault() is not { } last)
        {
            return;
        }

        lock (Deferred!)
        {
            for (var i = 0; i < ctx.Checks.Items.Count; i++)
            {
                if (ctx.Checks.Items[i] is { Passed: null, Rubric: { } rubric })
                {
                    Deferred.Add(new OpenCheck(caseId, round, i, rubric, last.Input, last.Output));
                }
            }
        }
    }

    /// <summary>
    /// Runs the cases once per cell of <see cref="EvalRunOptions.Matrix"/>, each on a throw-away copy of the agent from
    /// <paramref name="variants"/>. After the configured rounds, a case gets the rounds its stability suggests, up to
    /// <see cref="EvalRunOptions.MaxMatrixRounds"/>. The judge reads only the rubric, the message and the answer, in an order shuffled
    /// across cells, so it cannot tell which cell wrote what. The cost and time budgets cover the whole sweep, judge included.
    /// The driver of this runner is not used.
    /// </summary>
    public async Task<EvalMatrixReport> RunMatrixAsync(
        IReadOnlyList<EvalCase> cases, EvalRunOptions options, IEvalVariantProvider variants, CancellationToken cancellationToken,
        Action<EvalMatrixCell, EvalProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(variants);
        ValidateMatrix(options);

        var time = clock ?? TimeProvider.System;
        var startedAt = time.GetUtcNow();
        var cells = options.Matrix.Select(c => new Cell(c)).ToList();
        foreach (var cell in cells)
        {
            // Runs with an error or an open check are not ready: they run again.
            var earlier = options.Resume?.Cells.FirstOrDefault(c => c.Cell == cell.Definition);
            cell.Results.AddRange(earlier?.Report.Results.Where(r => r.Error is null && r.Checks.All(k => k.Passed is not null)) ?? []);
        }

        var selected = cases.Where(c => options.CaseIds.Count == 0 || options.CaseIds.Contains(c.Id)).Select(c => c.Id).ToList();
        var resumedCost = cells.Sum(c => c.Results.Sum(r => r.Cost));
        var random = new Random(options.JudgeSeed);
        string? exceeded = null;
        decimal Spent() => cells.Sum(c => c.Results.Sum(r => r.Cost)) - resumedCost;
        string? Over() => BudgetReason(options, Spent(), time.GetUtcNow() - startedAt);
        try
        {
            // What each cell still has to run: case id and how many more rounds.
            var work = cells.ToDictionary(c => c, c => Missing(c, selected, options));
            while (exceeded is null && work.Values.Any(w => w.Count > 0))
            {
                foreach (var (cell, pending) in work)
                {
                    exceeded ??= await RunCellAsync(cell, pending, cases, options, variants, startedAt, Spent, progress, cancellationToken);
                }

                exceeded ??= Over();
                await JudgeShuffledAsync(cells, random, Over, cancellationToken);
                exceeded ??= Over();
                foreach (var cell in cells)
                {
                    // Only what the stability asks for now: a first pass that could not run is not tried again.
                    var ran = selected.Where(id => cell.Results.Any(r => r.CaseId == id)).ToList();
                    work[cell] = Missing(cell, ran, options);
                }
            }
        }
        finally
        {
            foreach (var cell in cells.Where(c => c.Variant is not null))
            {
                try
                {
                    await cell.Variant!.DisposeAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    cell.Skipped.Add($"the throw-away copy of {cell.Definition.Model} could not be deleted ({ex.GetType().Name}); delete it by hand");
                }
            }
        }

        return new EvalMatrixReport(
            cells.Select(c => new EvalCellResult(
                c.Definition,
                new EvalReport(
                    options.Rounds,
                    c.Results.OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Round).ToList(),
                    c.Skipped.Distinct(StringComparer.Ordinal).ToList(),
                    exceeded),
                c.Error)).ToList(),
            options.JudgeSeed,
            exceeded);
    }

    // What a cell still has to run: the configured rounds, then the ones the stability of a fully judged case suggests.
    private static List<(string Id, int Rounds)> Missing(Cell cell, IReadOnlyList<string> caseIds, EvalRunOptions options)
    {
        var work = new List<(string Id, int Rounds)>();
        foreach (var id in caseIds)
        {
            var runs = cell.Results.Where(r => r.CaseId == id).ToList();
            var target = options.Rounds;
            if (runs.Count >= options.Rounds)
            {
                // A case with an open check has no known pass rate, so more rounds would not be aimed at anything.
                target = runs.All(r => r.Checks.All(k => k.Passed is not null))
                    ? Math.Min(EvalStatistics.SuggestedRounds(runs.Count(r => r.Failures.Count == 0), runs.Count), options.MaxMatrixRounds)
                    : runs.Count;
            }

            if (target > runs.Count)
            {
                work.Add((id, target - runs.Count));
            }
        }

        return work;
    }

    /// <summary>Throws <see cref="ArgumentException"/> when the options cannot run as a sweep.</summary>
    internal static void ValidateMatrix(EvalRunOptions options)
    {
        options.Validate();
        if (options.Matrix.Count == 0 || options.Matrix.Distinct().Count() != options.Matrix.Count)
        {
            throw new ArgumentException("A sweep needs at least one cell and no cell twice.", nameof(options));
        }

        if (options.MaxMatrixRounds < options.Rounds || options.MaxMatrixRounds > EvalRunOptions.MaxRounds)
        {
            throw new ArgumentException($"MaxMatrixRounds must be between Rounds and {EvalRunOptions.MaxRounds}.", nameof(options));
        }
    }

    private async Task<string?> RunCellAsync(
        Cell cell, List<(string Id, int Rounds)> pending, IReadOnlyList<EvalCase> cases, EvalRunOptions options, IEvalVariantProvider variants,
        DateTimeOffset startedAt, Func<decimal> spent, Action<EvalMatrixCell, EvalProgress>? progress, CancellationToken cancellationToken)
    {
        if (cell.Error is not null || pending.Count == 0)
        {
            return null;
        }

        var time = clock ?? TimeProvider.System;
        try
        {
            cell.Variant ??= await variants.CreateAsync(cell.Definition, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cell.Error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }

        foreach (var group in pending.GroupBy(p => p.Rounds))
        {
            var elapsed = time.GetUtcNow() - startedAt;
            if (BudgetReason(options, spent(), elapsed) is { } over)
            {
                return over;
            }

            // The last round each case has, not its count: a resumed cell can have gaps.
            var done = cell.Results.GroupBy(r => r.CaseId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(r => r.Round), StringComparer.Ordinal);
            var cellOptions = new EvalRunOptions
            {
                Rounds = group.Key,
                Concurrency = options.Concurrency,
                MaxCostUsd = options.MaxCostUsd - spent(),
                MaxMinutes = options.MaxMinutes - elapsed.TotalMinutes,
                CaseIds = group.Select(g => g.Id).ToList(),
                PollInterval = options.PollInterval,
                RunTimeout = options.RunTimeout,
                StartRetryDelay = options.StartRetryDelay,
                StartRetries = options.StartRetries,
                MaxAnswerCharacters = options.MaxAnswerCharacters,
                FixtureModelId = options.FixtureModelId,
            };
            var open = new List<OpenCheck>();
            var runner = new EvalRunner(cell.Variant.Driver, judge, clock) { Deferred = open };
            var report = await runner.RunAsync(
                cases, cellOptions, cancellationToken, progress is null ? null : p => progress(cell.Definition, p));
            cell.Results.AddRange(report.Results.Select(r => r with { Round = r.Round + done.GetValueOrDefault(r.CaseId) }));
            cell.Skipped.AddRange(report.Skipped);
            cell.Open.AddRange(open.Select(o => o with { Round = o.Round + done.GetValueOrDefault(o.CaseId) }));
            if (report.BudgetExceeded is not null)
            {
                // The cell saw only what was left of the budget; say the budget of the sweep.
                return BudgetReason(options, spent(), time.GetUtcNow() - startedAt) ?? report.BudgetExceeded;
            }
        }

        return null;
    }

    private async Task JudgeShuffledAsync(List<Cell> cells, Random random, Func<string?> over, CancellationToken cancellationToken)
    {
        var open = cells.SelectMany(c => c.Open.OrderBy(o => o.CaseId, StringComparer.Ordinal).ThenBy(o => o.Round).ThenBy(o => o.Index)
            .Select(o => (Cell: c, Check: o))).ToArray();
        random.Shuffle(open);
        foreach (var (cell, pending) in open)
        {
            if (over() is not null)
            {
                break;
            }

            var at = cell.Results.FindIndex(r => r.CaseId == pending.CaseId && r.Round == pending.Round);
            var result = cell.Results[at];
            var checks = result.Checks.ToList();
            var cost = 0m;
            try
            {
                if (await judge.JudgeAsync(pending.Rubric, pending.Input, pending.Answer, cancellationToken) is { } verdict)
                {
                    cost = Math.Max(0m, verdict.Cost);
                    checks[pending.Index] = checks[pending.Index] with { Passed = verdict.Passed, Note = "judge: " + verdict.Reason };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                checks[pending.Index] = checks[pending.Index] with { Note = "judge failed: " + ex.GetType().Name };
            }

            cell.Results[at] = result with { Checks = checks, Cost = result.Cost + cost, JudgeCost = result.JudgeCost + cost };
        }

        foreach (var cell in cells)
        {
            cell.Open.Clear();
        }
    }
}
