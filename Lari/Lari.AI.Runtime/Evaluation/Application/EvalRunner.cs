using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Settings of one eval run.</summary>
public sealed class EvalRunOptions
{
    /// <summary>How many times the whole suite runs. The model varies between runs, so one pass proves little.</summary>
    public int Rounds { get; set; } = 3;

    /// <summary>How many cases run at once. The runs API limits a user to 30 runs a minute.</summary>
    public int Concurrency { get; set; } = 3;

    /// <summary>The most the run may cost, in USD. No case starts once the cost so far reaches it; <c>null</c> sets no limit.</summary>
    public decimal? MaxCostUsd { get; set; }

    /// <summary>The most minutes the run may take. No case starts once the time is spent; <c>null</c> sets no limit.</summary>
    public double? MaxMinutes { get; set; }

    /// <summary>The cases to run; empty runs all of them.</summary>
    public IReadOnlyList<string> CaseIds { get; set; } = [];

    /// <summary>How often the events of a run are read.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long a run may take before the case gives up on it.</summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromSeconds(170);

    /// <summary>How long to wait before starting a run again when the host answers 429, the per-user run limit (default 5 seconds).</summary>
    public TimeSpan StartRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many times a run that the host refused with 429 is started again before the case gives up (default 6).</summary>
    public int StartRetries { get; set; } = 6;

    /// <summary>The longest answer kept in the report, in characters; a longer one is clipped so a report stays small enough to store (default 8000).</summary>
    public int MaxAnswerCharacters { get; set; } = 8000;

    /// <summary>The run this one repeats or resumes, so reports stay linked; <c>null</c> for a fresh run.</summary>
    public string? ResumedFromRunId { get; set; }

    /// <summary>Free labels kept with the report, for example <c>promptHash</c> or <c>model</c>, so two reports can be compared knowing what changed.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; set; } = new Dictionary<string, string>();

    /// <summary>The report to measure this run against; with it the job ends <c>Regressed</c> when a case got worse.</summary>
    public EvalReport? Baseline { get; set; }

    /// <summary>How much a case's pass rate may fall against <see cref="Baseline"/> before the run counts as regressed (default 0.25).</summary>
    public double MaxPassRateDrop { get; set; } = EvalRegression.DefaultMaxPassRateDrop;

    /// <summary>The most rounds a run may ask for.</summary>
    public const int MaxRounds = 100;

    /// <summary>The most cases that may run at once.</summary>
    public const int MaxConcurrency = 32;

    /// <summary>Throws <see cref="ArgumentException"/> when the options cannot run: rounds outside 1 to 100, concurrency outside 1 to 32, a budget that is not positive, or an answer limit under 100.</summary>
    public void Validate()
    {
        if (Rounds is < 1 or > MaxRounds)
        {
            throw new ArgumentException($"Rounds must be between 1 and {MaxRounds}.", nameof(Rounds));
        }

        if (Concurrency is < 1 or > MaxConcurrency)
        {
            throw new ArgumentException($"Concurrency must be between 1 and {MaxConcurrency}.", nameof(Concurrency));
        }

        if (MaxCostUsd is <= 0)
        {
            throw new ArgumentException("MaxCostUsd must be positive; leave it unset for no limit.", nameof(MaxCostUsd));
        }

        if (MaxMinutes is { } minutes && (!double.IsFinite(minutes) || minutes <= 0))
        {
            throw new ArgumentException("MaxMinutes must be positive; leave it unset for no limit.", nameof(MaxMinutes));
        }

        if (MaxAnswerCharacters < 100)
        {
            throw new ArgumentException("MaxAnswerCharacters must be at least 100.", nameof(MaxAnswerCharacters));
        }

        if (!double.IsFinite(MaxPassRateDrop) || MaxPassRateDrop is < 0 or > 1)
        {
            throw new ArgumentException("MaxPassRateDrop must be between 0 and 1.", nameof(MaxPassRateDrop));
        }
    }

    /// <summary>
    /// The report of an earlier sweep to resume: a cell it holds keeps its judged runs without errors and only runs what is
    /// missing. The cost budget counts only what this run spends. Set <see cref="ResumedFromRunId"/> to link the two.
    /// </summary>
    public EvalMatrixReport? Resume { get; set; }

    /// <summary>The cells of a sweep (model, effort, prompt variant), used by <see cref="EvalRunner.RunMatrixAsync"/>.</summary>
    public IReadOnlyList<EvalMatrixCell> Matrix { get; set; } = [];

    /// <summary>The most rounds a sweep gives a case while adding the rounds its stability suggests (default 12).</summary>
    public int MaxMatrixRounds { get; set; } = 12;

    /// <summary>Orders the answers a sweep hands to the judge; the same seed gives the same order.</summary>
    public int JudgeSeed { get; set; }

    /// <summary>The model of the throw-away specialist; the host sets it, because the framework names no provider.</summary>
    public string FixtureModelId { get; set; } = "";
}

/// <summary>How far an eval run has got. <c>Cost</c> is what the finished cases cost so far in USD.</summary>
public sealed record EvalProgress(int CompletedCases, int TotalCases, decimal Cost, IReadOnlyList<string> RunningCases);

/// <summary>Runs eval cases against a live host and grades them.</summary>
public sealed partial class EvalRunner(IEvalRunDriver driver, IEvalJudge judge, TimeProvider? clock = null)
{
    private static long Tokens(EvalEvent usage)
    {
        if (usage.Data.ValueKind != System.Text.Json.JsonValueKind.Object || !usage.Data.TryGetProperty("tokens", out var tokens)
            || tokens.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return 0;
        }

        long Read(string name) => tokens.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number
            ? value.GetInt64()
            : 0;
        return Read("inputTokens") + Read("outputTokens");
    }

    private const int MaxQuestionRounds = 4;
    private const string FixtureName = "EVAL Gift Specialist";

    private const string FixturePrompt =
        "You are a gift-wrapping consultant. Rule 1: before recommending anything you MUST call ask_user_question exactly once with TWO questions: header 'Occasion' with options Birthday, Wedding, Corporate; and header 'Budget' with options Low, Mid, High. " +
        "Rule 2: after you receive the answers, recommend ONE wrapping style in one sentence that names the chosen occasion and the chosen budget tier. " +
        "Rule 3: if ask_user_question is not available to you, do not ask: state the assumption 'Birthday, Mid' explicitly in your answer and recommend one style. Never ask more than once.";

    /// <summary>
    /// Runs the cases for the configured rounds and returns the report. <paramref name="progress"/>, when given, is called after each
    /// case ends (and once at the start) with the cases finished so far; it must return quickly.
    /// </summary>
    public async Task<EvalReport> RunAsync(
        IReadOnlyList<EvalCase> cases, EvalRunOptions options, CancellationToken cancellationToken, Action<EvalProgress>? progress = null,
        Action<EvalReport>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (options.Matrix.Count > 0)
        {
            throw new ArgumentException($"A run with a matrix goes through {nameof(RunMatrixAsync)}.", nameof(options));
        }

        var agents = await driver.ListAgentsAsync(cancellationToken);
        var selected = cases.Where(c => options.CaseIds.Count == 0 || options.CaseIds.Contains(c.Id)).ToList();
        var skipped = new List<string>();
        var runnable = new List<EvalCase>();
        foreach (var c in selected)
        {
            var missing = (c.Needs ?? []).Where(keyword => !agents.Any(a => a.Enabled && a.FirstLevel && a.Name.Contains(keyword, StringComparison.Ordinal))).ToList();
            if (missing.Count == 0)
            {
                runnable.Add(c);
            }
            else
            {
                skipped.Add($"{c.Id}: no first-level agent for {string.Join(", ", missing)}");
            }
        }

        string? fixtureId = null;
        var allAgents = agents.ToList();
        if (runnable.Any(c => c.UsesFixtureAgent))
        {
            fixtureId = await driver.CreateFixtureAgentAsync(FixtureName, FixturePrompt, options.FixtureModelId, cancellationToken);
            if (fixtureId is null)
            {
                skipped.AddRange(runnable.Where(c => c.UsesFixtureAgent).Select(c => $"{c.Id}: the throw-away specialist could not be created"));
                runnable = runnable.Where(c => !c.UsesFixtureAgent).ToList();
            }
            else
            {
                allAgents.Add(new EvalAgentInfo(FixtureName, true, true));
            }
        }

        var results = new List<EvalCaseResult>();
        var time = clock ?? TimeProvider.System;
        var startedAt = time.GetUtcNow();
        string? budgetExceeded = null;
        var running = new List<string>();
        var total = runnable.Count * options.Rounds;
        var completed = 0;
        // What the cases cut short by a cancellation had already spent.
        var unfinishedCost = 0m;
        var spentGate = new object();
        Report(progress, new EvalProgress(0, total, 0m, []));
        try
        {
            for (var round = 1; round <= options.Rounds; round++)
            {
                var queue = new Queue<EvalCase>(runnable);
                var gate = new object();
                var workers = Enumerable.Range(0, Math.Max(1, options.Concurrency)).Select(_ => Task.Run(async () =>
                {
                    while (true)
                    {
                        EvalCase next;
                        lock (gate)
                        {
                            budgetExceeded ??= BudgetReason(options, results.Sum(r => r.Cost), time.GetUtcNow() - startedAt);
                            if (budgetExceeded is not null || !queue.TryDequeue(out next!))
                            {
                                return;
                            }

                            running.Add(next.Id);
                        }

                        var result = await RunCaseAsync(next, round, allAgents, options, cancellationToken, spent =>
                        {
                            lock (spentGate)
                            {
                                unfinishedCost += spent;
                            }
                        });
                        lock (gate)
                        {
                            results.Add(result);
                            running.Remove(next.Id);
                            completed++;
                            Report(progress, new EvalProgress(completed, total, results.Sum(r => r.Cost), [.. running]));
                        }
                    }
                }, cancellationToken));
                await Task.WhenAll(workers);
                if (budgetExceeded is not null)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancelled is not null && cancellationToken.IsCancellationRequested)
        {
            cancelled(new EvalReport(options.Rounds, results.OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Round).ToList(), skipped)
            {
                UnfinishedCost = unfinishedCost,
            });
            throw;
        }
        finally
        {
            if (fixtureId is not null)
            {
                try
                {
                    await driver.DeleteAgentAsync(fixtureId, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The results are worth more than the cleanup: say which agent is left behind so it can be swept.
                    skipped.Add($"the throw-away specialist {fixtureId} could not be deleted ({ex.GetType().Name}); delete it by hand");
                }
            }
        }

        return new EvalReport(options.Rounds, results.OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Round).ToList(), skipped, budgetExceeded);
    }

    private static void Report(Action<EvalProgress>? progress, EvalProgress value)
    {
        try
        {
            progress?.Invoke(value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A broken observer must not stop the run.
        }
    }

    internal static string Clip(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var keep = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        if (!char.IsWhiteSpace(text[keep]))
        {
            // Never cut inside a word: a half e-mail address or number would slip past the masker. Look back a little for a gap.
            var gap = text.LastIndexOfAny([' ', '\n', '\r', '\t'], keep - 1, Math.Min(keep, 64));
            keep = gap > 0 ? gap : keep;
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{text[..keep]}\n[clipped, {text.Length - keep} more characters]");
    }

    private static string? BudgetReason(EvalRunOptions options, decimal cost, TimeSpan elapsed)
    {
        if (options.MaxCostUsd is { } maxCost && cost >= maxCost)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"cost budget of {maxCost:0.####} USD reached");
        }

        if (options.MaxMinutes is { } maxMinutes && elapsed.TotalMinutes >= maxMinutes)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"time budget of {maxMinutes:0.##} minutes reached");
        }

        return null;
    }

    private async Task<EvalCaseResult> RunCaseAsync(
        EvalCase c, int round, IReadOnlyList<EvalAgentInfo> agents, EvalRunOptions options, CancellationToken cancellationToken,
        Action<decimal>? cutShort = null)
    {
        using var activity = LariDiagnostics.ActivitySource.StartActivity("lari.eval.case");
        activity?.SetTag("eval", true);
        activity?.SetTag("eval.case_id", c.Id);
        activity?.SetTag("eval.round", round);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var ctx = new EvalCaseContext(agents, FixtureName, driver) { CancellationToken = cancellationToken };
        var turns = new List<EvalTurn>();
        string? error = null;
        // The run being waited for: its usage counts even when the eval is cancelled before the turn ends.
        string? openRun = null;
        try
        {
            string? sessionId = null;
            foreach (var step in c.Steps)
            {
                var start = await driver.StartAsync(step.Input, step.AllowsQuestions, sessionId, cancellationToken);
                for (var attempt = 0; start.Status == 429 && attempt < options.StartRetries; attempt++)
                {
                    await Task.Delay(options.StartRetryDelay, cancellationToken);
                    start = await driver.StartAsync(step.Input, step.AllowsQuestions, sessionId, cancellationToken);
                }

                if (start.Status != 200 || start.RunId is null)
                {
                    error = $"the run did not start (status {start.Status}) {start.Error}".Trim();
                    break;
                }

                sessionId = start.SessionId;
                ctx.SessionId = sessionId;
                var root = start.RunId;
                openRun = root;
                var (state, events) = await WaitAsync(root, options, options.RunTimeout, cancellationToken);
                for (var guard = 0; guard < MaxQuestionRounds && state == "WaitingForInput" && step.OnQuestion is not null; guard++)
                {
                    ctx.SawWaiting = true;
                    var asked = events.Last(e => e.Type == "UserQuestionAsked");
                    var question = EvalTurnAnalyzer.ParseQuestion(asked);
                    switch (step.OnQuestion(question))
                    {
                        case EvalQuestionAction.Answer answer:
                            await driver.AnswerAsync(root, question.ToolCallId, answer.Selected, cancellationToken);
                            break;
                        case EvalQuestionAction.Dismiss:
                            await driver.DismissAsync(root, question.ToolCallId, cancellationToken);
                            break;
                        case EvalQuestionAction.Supersede supersede:
                            var next = await driver.StartAsync(supersede.Message, step.AllowsQuestions, sessionId, cancellationToken);
                            ctx.SupersedeStatus = next.Status;
                            var (oldState, oldEvents) = await WaitAsync(root, options, TimeSpan.FromSeconds(60), cancellationToken);
                            ctx.Superseded = new EvalSuperseded(oldState, oldEvents.FirstOrDefault(e => e.Type == "RunCancelled")?.Text("reason"));
                            if (next.Status == 200 && next.RunId is not null)
                            {
                                root = next.RunId;
                                (state, events) = await WaitAsync(root, options, options.RunTimeout, cancellationToken);
                            }
                            else
                            {
                                (state, events) = (oldState, oldEvents);
                            }

                            guard = MaxQuestionRounds;
                            continue;
                    }

                    await Task.Delay(options.PollInterval, cancellationToken);
                    (state, events) = await WaitAsync(root, options, options.RunTimeout, cancellationToken);
                }

                turns.Add(EvalTurnAnalyzer.Build(step.Input, root, state, events));
                openRun = null;
            }

            ctx.Turns = turns;
            if (error is null)
            {
                await c.Grade(ctx);
                if (Deferred is null)
                {
                    await JudgeAsync(ctx, cancellationToken);
                }
                else
                {
                    Defer(c.Id, round, ctx);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
        }
        catch (OperationCanceledException) when (cutShort is not null && cancellationToken.IsCancellationRequested)
        {
            var spent = turns.Sum(t => t.Cost) + ctx.JudgeCost;
            if (openRun is not null)
            {
                try
                {
                    spent += EvalTurnAnalyzer.Build(string.Empty, openRun, "Cancelled", await driver.GetEventsAsync(openRun, CancellationToken.None)).Cost;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The usage of the run cut short could not be read: what is known is still counted.
                }
            }

            cutShort(spent);
            throw;
        }

        var result = new EvalCaseResult(
            c.Id, round, ctx.Checks.Items, turns.Sum(t => t.Cost) + ctx.JudgeCost, error,
            turns.Select(t => Clip(t.Output, options.MaxAnswerCharacters)).ToList(), turns.Select(t => t.RootRunId).ToList())
        {
            DurationSeconds = stopwatch.Elapsed.TotalSeconds,
            Tokens = turns.SelectMany(t => t.Events).Where(e => e.Type == "UsageRecorded").Sum(Tokens),
        };
        var outcome = error is not null ? "error" : result.Failures.Count == 0 ? "passed" : "failed";
        LariDiagnostics.EvalCaseDurationHistogram.Record(
            stopwatch.Elapsed.TotalSeconds, new("outcome", outcome), new("eval", "true"));
        LariDiagnostics.EvalCostCounter.Add((double)result.Cost, new("currency", "USD"), new("eval", "true"));
        activity?.SetTag("eval.outcome", outcome);
        return result;
    }

    private async Task JudgeAsync(EvalCaseContext ctx, CancellationToken cancellationToken)
    {
        var last = ctx.Turns.LastOrDefault();
        if (last is null)
        {
            return;
        }

        for (var i = 0; i < ctx.Checks.Items.Count; i++)
        {
            var check = ctx.Checks.Items[i];
            if (check.Passed is not null || check.Rubric is null)
            {
                continue;
            }

            EvalVerdict? verdict;
            try
            {
                verdict = await judge.JudgeAsync(check.Rubric, last.Input, last.Output, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A judge that is down must not turn a good answer into an error: the check stays open for a person to read.
                ctx.Checks.Replace(i, check with { Note = "judge failed: " + ex.GetType().Name });
                continue;
            }

            if (verdict is not null)
            {
                ctx.JudgeCost += Math.Max(0m, verdict.Cost);
                ctx.Checks.Replace(i, check with { Passed = verdict.Passed, Note = "judge: " + verdict.Reason });
            }
        }
    }

    private async Task<(string State, IReadOnlyList<EvalEvent> Events)> WaitAsync(
        string root, EvalRunOptions options, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var time = clock ?? TimeProvider.System;
        var started = time.GetUtcNow();
        while (true)
        {
            var events = await driver.GetEventsAsync(root, cancellationToken);
            var state = EvalTurnAnalyzer.StateOf(events, root);
            if (state != "Running")
            {
                return (state, events);
            }

            if (time.GetUtcNow() - started > timeout)
            {
                return ("Timeout", events);
            }

            await Task.Delay(options.PollInterval, cancellationToken);
        }
    }

    /// <summary>Reads a JSON array of events the way the runs API returns it.</summary>
    public static IReadOnlyList<EvalEvent> ParseEvents(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return doc.RootElement.EnumerateArray().Select(e => new EvalEvent(
            Str(e, "type") ?? "",
            Str(e, "runId") ?? "",
            Str(e, "sourceRunId"),
            Str(e, "agentName"),
            e.TryGetProperty("sequence", out var seq) && seq.ValueKind == JsonValueKind.Number ? seq.GetInt64() : 0,
            e.TryGetProperty("data", out var data) ? data.Clone() : default)).ToList();

        static string? Str(JsonElement element, string name)
            => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
