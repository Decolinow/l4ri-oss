using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Runtime.Observability.Application;

namespace Lari.AI.Runtime;

/// <summary>
/// The telemetry of the runtime: one <see cref="ActivitySource"/> and one <see cref="Meter"/>, both named <see cref="ServiceName"/>, plus helpers that record the metrics. Labels use fixed vocabularies and never carry a tenant, user, run or text, so the number of series stays bounded.
/// </summary>
public static class LariDiagnostics
{
    /// <summary>Name of the activity source and of the meter.</summary>
    public const string ServiceName = "Lari.AI.Runtime";

    // Histogram bucket boundaries in seconds. Without advice the OpenTelemetry SDK uses its millisecond defaults (0, 5, 10, 25 ... 10000),
    // which put every run of a few hundred milliseconds in the first bucket and make the percentiles meaningless.
    internal static readonly double[] RunDurationBuckets = [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800];
    internal static readonly long[] RunLoopBuckets = [0, 1, 2, 4, 6, 8, 12, 16, 20, 24, 32, 40, 48, 64, 96];
    internal static readonly double[] ShortDurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];
    internal static readonly double[] CliDurationBuckets = [0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600];
    // Model calls last from a fraction of a second (a short answer) to minutes (long reasoning or a large output).
    internal static readonly double[] ModelCallDurationBuckets = [0.1, 0.25, 0.5, 1, 2, 5, 10, 20, 30, 60, 120];
    internal static readonly double[] TimeToFirstTokenBuckets = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60];
    private static InstrumentAdvice<double> Buckets(double[] boundaries) => new() { HistogramBucketBoundaries = boundaries };

    // Activities (Tracing)
    /// <summary>The source of the runtime's traces.</summary>
    public static readonly ActivitySource ActivitySource = new(ServiceName);

    // Metrics
    /// <summary>The meter of the runtime's metrics.</summary>
    public static readonly Meter Meter = new(ServiceName);
    /// <summary>The <c>lari.agent.runs</c> counter (unit <c>{run}</c>). Total number of agent runs started.</summary>
    public static readonly Counter<long> AgentRunsCounter = Meter.CreateCounter<long>("lari.agent.runs", unit: "{run}", description: "Total number of agent runs started");
    /// <summary>The <c>lari.tool.invocations</c> counter (unit <c>{call}</c>). Total number of tool calls.</summary>
    public static readonly Counter<long> ToolInvocationsCounter = Meter.CreateCounter<long>("lari.tool.invocations", unit: "{call}", description: "Total number of tool calls");
    /// <summary>The <c>lari.agent.run_duration</c> histogram (unit <c>s</c>). Duration of agent runs.</summary>
    public static readonly Histogram<double> RunDurationHistogram = Meter.CreateHistogram<double>("lari.agent.run_duration", unit: "s", description: "Duration of agent runs", advice: Buckets(RunDurationBuckets));

    /// <summary>
    /// Terminal outcome of an agent run, tagged by <c>agent</c> and
    /// <c>status</c> (<c>completed</c>/<c>failed</c>/<c>cancelled</c>) —
    /// the error-rate signal <see cref="AgentRunsCounter"/> alone can't give
    /// you, since it only counts starts. It is the basis of an error-rate or
    /// availability objective.
    /// </summary>
    public static readonly Counter<long> RunOutcomesCounter = Meter.CreateCounter<long>(
        "lari.agent.run_outcomes", unit: "{run}", description: "Terminal outcome of agent runs, tagged by status");

    /// <summary>Tool rounds (model iterations) of a run that completed or was capped, by <c>agent</c>.</summary>
    public static readonly Histogram<long> RunIterationsHistogram = Meter.CreateHistogram<long>(
        "lari.run.iterations", unit: "{iteration}", description: "Iterations of a run that completed or was capped", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = RunLoopBuckets });

    /// <summary>Tool calls of a run that completed or was capped, by <c>agent</c>.</summary>
    public static readonly Histogram<long> RunToolCallsHistogram = Meter.CreateHistogram<long>(
        "lari.run.tool_calls", unit: "{call}", description: "Tool calls of a run that completed or was capped", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = RunLoopBuckets });

    /// <summary>Runs a limit capped, by <c>agent</c> and <c>limit</c>.</summary>
    public static readonly Counter<long> RunsCappedCounter = Meter.CreateCounter<long>(
        "lari.run.capped", unit: "{run}", description: "Runs a limit capped, tagged by agent and limit");

    /// <summary>Counts a run that a limit capped.</summary>
    public static void RecordRunCapped(string agent, string limit)
        => RunsCappedCounter.Add(1, new KeyValuePair<string, object?>("agent", agent), new KeyValuePair<string, object?>("limit", limit));

    /// <summary>Records how much of the loop limits a run used.</summary>
    public static void RecordRunLoop(string agent, int iterations, int toolCalls)
    {
        var tag = new KeyValuePair<string, object?>("agent", agent);
        RunIterationsHistogram.Record(iterations, tag);
        RunToolCallsHistogram.Record(toolCalls, tag);
    }

    /// <summary>
    /// Stored secrets that were refused instead of used, tagged by <c>module</c> and <c>reason</c>
    /// (<c>no_encryption_service</c>, <c>plaintext</c>, <c>undecryptable</c>). Never tagged with a value.
    /// </summary>
    public static readonly Counter<long> SecretsRefusedCounter = Meter.CreateCounter<long>(
        "lari.secrets.refused", unit: "{secret}", description: "Stored secrets refused because they were plaintext or could not be decrypted");

    /// <summary>
    /// Budget decisions that touched a run, tagged only by <c>outcome</c>: <c>alert</c> (a budget crossed its alert
    /// threshold when the run started) or <c>exceeded</c> (a budget stopped the run). Never tagged with a tenant, user,
    /// agent or budget id, so the cardinality is two series.
    /// </summary>
    public static readonly Counter<long> BudgetOutcomesCounter = Meter.CreateCounter<long>(
        "lari.budget.outcomes", unit: "{event}", description: "Budget alerts and budget-exceeded stops of agent runs, tagged by outcome");

    /// <summary>
    /// Hook executions, tagged by <c>outcome</c> (<c>completed</c>, <c>failed</c> or <c>cancelled</c>) and <c>action</c> (the hook action type:
    /// <c>ExecuteTool</c>, <c>BashCommand</c> or <c>Script</c>). Counted with the <c>HookCompleted</c>/<c>HookFailed</c> run events. Never
    /// tagged with a hook name, tool, tenant or agent, so the cardinality is at most nine series.
    /// </summary>
    public static readonly Counter<long> HookExecutionsCounter = Meter.CreateCounter<long>(
        "lari.hook.executions", unit: "{hook}", description: "Hook executions, tagged by outcome and action type");

    /// <summary>Counts a hook execution, by outcome and action type.</summary>
    public static void RecordHookExecution(string outcome, string action)
        => HookExecutionsCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("action", action));

    /// <summary>
    /// Guardrail evaluations, tagged by <c>stage</c>, <c>verdict</c> (what the layers concluded) and <c>mode</c> (<c>Observe</c> or
    /// <c>Enforce</c>). Never tagged with a tenant, agent, tool or reason code.
    /// </summary>
    public static readonly Counter<long> GuardrailEvaluationsCounter = Meter.CreateCounter<long>(
        "lari.guardrail.evaluations", unit: "{evaluation}", description: "Guardrail evaluations, by stage, verdict and mode");

    /// <summary>Time a guardrail layer took, tagged by <c>layer</c> and <c>outcome</c> (<c>completed</c>, <c>failed</c> or <c>timeout</c>).</summary>
    public static readonly Histogram<double> GuardrailLayerDurationHistogram = Meter.CreateHistogram<double>(
        "lari.guardrail.layer_duration", unit: "s", description: "Time a guardrail layer took, by layer and outcome");

    /// <summary>The cost in USD of decision-model checks whose adapter knows the price, tagged by <c>provider</c>.</summary>
    public static readonly Counter<double> GuardrailCostCounter = Meter.CreateCounter<double>(
        "lari.guardrail.cost", unit: "USD", description: "Cost of guardrail decision-model checks");

    /// <summary>
    /// Bytes a workspace holds, observed when a file tool checks a quota, tagged only by <c>scope</c> (<c>session</c> or
    /// <c>tenant</c>). Nothing is recorded for a quota that is turned off.
    /// </summary>
    public static readonly Histogram<long> WorkspaceUsageHistogram = Meter.CreateHistogram<long>(
        "lari.workspace.usage", unit: "By", description: "Bytes held by a workspace when a file tool checked its quota");

    /// <summary>Records the usage of a workspace, by scope.</summary>
    public static void RecordWorkspaceUsage(string scope, long bytes)
        => WorkspaceUsageHistogram.Record(bytes, new KeyValuePair<string, object?>("scope", scope));

    // Approvals (a tool call that waits for a person, inline in a run or as a background action). Never tagged with a run, user,
    // tenant, tool or agent: a fixed vocabulary of four outcomes.
    internal static readonly double[] ApprovalWaitBuckets = [1, 5, 15, 60, 300, 900, 3600, 14400];
    /// <summary>Label value: an approval was requested.</summary>
    public const string ApprovalOutcomeRequested = "requested";
    /// <summary>Label value: an approval was granted.</summary>
    public const string ApprovalOutcomeApproved = "approved";
    /// <summary>Label value: an approval was rejected.</summary>
    public const string ApprovalOutcomeRejected = "rejected";
    /// <summary>Label value: an approval expired before a decision.</summary>
    public const string ApprovalOutcomeExpired = "expired";

    /// <summary>
    /// Approval requests and their decisions, tagged only by <c>outcome</c>: <c>requested</c> (a call started to wait), then
    /// <c>approved</c>, <c>rejected</c> or <c>expired</c>. Counts inline run approvals and background action approvals alike.
    /// </summary>
    public static readonly Counter<long> ApprovalRequestsCounter = Meter.CreateCounter<long>(
        "lari.approval.requests", unit: "{request}", description: "Approval requests and their decisions, by outcome (requested, approved, rejected, expired)");

    /// <summary>Time an approval waited, from the request to the decision (or to its expiry), tagged by <c>outcome</c> (approved, rejected, expired).</summary>
    public static readonly Histogram<double> ApprovalWaitDurationHistogram = Meter.CreateHistogram<double>(
        "lari.approval.wait_duration", unit: "s", description: "Time an approval waited before it was decided or expired", advice: Buckets(ApprovalWaitBuckets));

    /// <summary>Counts a requested approval.</summary>
    public static void RecordApprovalRequested()
        => ApprovalRequestsCounter.Add(1, new KeyValuePair<string, object?>("outcome", ApprovalOutcomeRequested));

    /// <param name="outcome">One of approved, rejected or expired.</param>
    /// <param name="wait">How long the request waited; <c>null</c> when the request time is unknown (then only the counter moves).</param>
    public static void RecordApprovalDecision(string outcome, TimeSpan? wait)
    {
        ApprovalRequestsCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (wait is { } waited)
        {
            ApprovalWaitDurationHistogram.Record(Math.Max(0, waited.TotalSeconds), new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    // Background actions: one count per state change, labelled by the state it entered.
    /// <summary>Label value: the action waits for a decision.</summary>
    public const string BackgroundStateRequested = "requested";
    /// <summary>Label value: the action was approved.</summary>
    public const string BackgroundStateApproved = "approved";
    /// <summary>Label value: the action was rejected.</summary>
    public const string BackgroundStateRejected = "rejected";
    /// <summary>Label value: the action was cancelled.</summary>
    public const string BackgroundStateCancelled = "cancelled";
    /// <summary>Label value: the action expired before a decision.</summary>
    public const string BackgroundStateExpired = "expired";
    /// <summary>Label value: the action ran and succeeded.</summary>
    public const string BackgroundStateSucceeded = "succeeded";
    /// <summary>Label value: the action ran and failed.</summary>
    public const string BackgroundStateFailed = "failed";

    /// <summary>The <c>lari.background.actions</c> counter (unit <c>{action}</c>). Background action state changes, by the state entered (requested, approved, rejected, cancelled, expired, succeeded, failed).</summary>
    public static readonly Counter<long> BackgroundActionsCounter = Meter.CreateCounter<long>(
        "lari.background.actions", unit: "{action}", description: "Background action state changes, by the state entered (requested, approved, rejected, cancelled, expired, succeeded, failed)");

    /// <summary>Counts the entry of a background action into the state.</summary>
    public static void RecordBackgroundAction(string state)
        => BackgroundActionsCounter.Add(1, new KeyValuePair<string, object?>("state", state));

    // When the oldest pending background action was requested, as the executor's sweep last read it from the store (ticks of UTC; 0 = none).
    private static long _oldestPendingActionTicks;

    /// <summary>Sets when the oldest action still waiting for a decision was requested; <c>null</c> when none waits. Set by the executor's sweep.</summary>
    internal static void SetOldestPendingAction(DateTimeOffset? requestedAt)
        => Interlocked.Exchange(ref _oldestPendingActionTicks, requestedAt?.UtcTicks ?? 0);

    internal static double OldestPendingActionAgeSeconds(DateTimeOffset now)
    {
        var ticks = Interlocked.Read(ref _oldestPendingActionTicks);
        return ticks == 0 ? 0 : Math.Max(0, (now.UtcTicks - ticks) / (double)TimeSpan.TicksPerSecond);
    }

    /// <summary>
    /// Gauge <c>lari.background.actions.oldest_pending_age</c> (seconds): age of the oldest background action that waits for a decision.
    /// </summary>
    public static readonly ObservableGauge<double> OldestPendingActionAgeGauge = Meter.CreateObservableGauge(
        "lari.background.actions.oldest_pending_age",
        () => OldestPendingActionAgeSeconds(DateTimeOffset.UtcNow),
        unit: "s",
        description: "Age of the oldest background action that waits for a decision (0 when none waits)");

    // RAG queries, tagged by the retrieval mode that ran. Never tagged with a collection, tenant or query text.
    /// <summary>Label value: a vector search.</summary>
    public const string RagModeVector = "vector";
    /// <summary>Label value: a keyword (text) search.</summary>
    public const string RagModeText = "text";
    /// <summary>Label value: a hybrid of vector and keyword search.</summary>
    public const string RagModeHybrid = "hybrid";
    /// <summary>Label value: a graph search.</summary>
    public const string RagModeGraph = "graph";
    /// <summary>Label value: a fusion of several retrieval modes.</summary>
    public const string RagModeFusion = "fusion";

    /// <summary>The <c>lari.rag.query.duration</c> histogram (unit <c>s</c>). Duration of RAG collection searches, by retrieval mode.</summary>
    public static readonly Histogram<double> RagQueryDurationHistogram = Meter.CreateHistogram<double>(
        "lari.rag.query.duration", unit: "s", description: "Duration of RAG collection searches, by retrieval mode", advice: Buckets(ShortDurationBuckets));
    /// <summary>The <c>lari.rag.query.results</c> histogram (unit <c>{result}</c>). Results a RAG collection search returned, by retrieval mode.</summary>
    public static readonly Histogram<long> RagQueryResultsHistogram = Meter.CreateHistogram<long>(
        "lari.rag.query.results", unit: "{result}", description: "Results a RAG collection search returned, by retrieval mode", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [0, 1, 3, 5, 10, 20, 50] });

    /// <param name="mode">One of vector, text, hybrid, graph or fusion.</param>
    public static void RecordRagQuery(string mode, double seconds, int results)
    {
        var tag = new KeyValuePair<string, object?>("mode", mode);
        RagQueryDurationHistogram.Record(seconds, tag);
        RagQueryResultsHistogram.Record(results, tag);
    }

    /// <summary>The <c>lari.rag.query.degraded</c> counter (unit <c>{query}</c>). RAG collection searches in which a stage failed or was skipped, by stage (<c>keyword</c>, <c>graph</c>, <c>graph-rescore</c>, <c>reranker</c>, <c>score-floor</c>, <c>search</c>).</summary>
    public static readonly Counter<long> RagQueryDegradedCounter = Meter.CreateCounter<long>(
        "lari.rag.query.degraded", unit: "{query}", description: "RAG collection searches in which a stage failed or was skipped, by stage");

    /// <param name="stage">The stage that failed or was skipped.</param>
    public static void RecordRagQueryDegraded(string stage)
        => RagQueryDegradedCounter.Add(1, new KeyValuePair<string, object?>("stage", stage));

    /// <summary>The <c>lari.rag.stage.duration</c> histogram (unit <c>s</c>). Duration of one stage of a RAG collection search, by <c>stage</c>.</summary>
    public static readonly Histogram<double> RagStageDurationHistogram = Meter.CreateHistogram<double>(
        "lari.rag.stage.duration", unit: "s", description: "Duration of the stages of RAG collection searches", advice: Buckets(ShortDurationBuckets));

    /// <summary>
    /// Starts the span <c>rag.{stage}</c> and, on dispose, records <c>lari.rag.stage.duration</c>. The stage is one of <c>hyde</c>,
    /// <c>vector</c>, <c>keyword</c>, <c>graph</c>, <c>graph_rescore</c>, <c>fusion</c>, <c>reranker</c> and <c>citations</c>.
    /// </summary>
    internal static RagStage BeginRagStage(string stage)
        => new(stage, ActivitySource.StartActivity($"rag.{stage}", ActivityKind.Internal), Stopwatch.GetTimestamp());

    internal readonly struct RagStage(string stage, Activity? activity, long started) : IDisposable
    {
        public void Dispose()
        {
            RagStageDurationHistogram.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("stage", stage));
            activity?.Dispose();
        }
    }

    /// <summary>Label value: a budget alert threshold was reached.</summary>
    public const string BudgetOutcomeAlert = "alert";
    /// <summary>Label value: a budget was exceeded.</summary>
    public const string BudgetOutcomeExceeded = "exceeded";

    /// <param name="outcome">One of <see cref="BudgetOutcomeAlert"/> or <see cref="BudgetOutcomeExceeded"/>.</param>
    public static void RecordBudgetOutcome(string outcome)
        => BudgetOutcomesCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>
    /// Successful image, speech, video and avatar generation calls the cost-recording clients saw, tagged by <c>kind</c> and
    /// <c>outcome</c>: <c>recorded</c> (priced and written to the generation ledger), <c>unpriced</c> (no cost could be computed;
    /// an unpriced row is written to the usage ledger) or <c>failed</c> (the cost step itself failed; the generation succeeded).
    /// Never tagged with a tenant, user, provider or model.
    /// </summary>
    public static readonly Counter<long> GenerationUsageCounter = Meter.CreateCounter<long>(
        "lari.generation.usage", unit: "{call}", description: "Generation calls costed by the cost-recording clients, tagged by kind and outcome");

    /// <summary>Label value: the cost was recorded.</summary>
    public const string GenerationOutcomeRecorded = "recorded";
    /// <summary>Label value: the usage was recorded without a price.</summary>
    public const string GenerationOutcomeUnpriced = "unpriced";
    /// <summary>Label value: the usage could not be recorded.</summary>
    public const string GenerationOutcomeFailed = "failed";

    /// <summary>
    /// Ledger rows the store did not take at once, tagged by <c>outcome</c> (<c>parked</c>: kept in the durable outbox and replayed
    /// later; <c>lost</c>: neither written nor parked, which also logs an Error) and <c>purpose</c> (the enum name). A run never
    /// fails because of one. Never tagged with a tenant, user or id.
    /// </summary>
    public static readonly Counter<long> LedgerWriteFailuresCounter = Meter.CreateCounter<long>(
        "lari.ledger.write_failures", unit: "{row}", description: "Usage ledger rows the store did not accept at once, by outcome (parked or lost) and purpose");

    /// <summary>Supplies the number of rows parked in this instance's ledger outbox; set by the ledger writer that owns the outbox.</summary>
    internal static Func<int> OutboxPending { get; set; } = static () => 0;

    /// <summary>
    /// Gauge <c>lari.ledger.outbox_pending</c>: usage ledger rows parked in this instance's outbox, waiting for the store.
    /// </summary>
    public static readonly ObservableGauge<int> LedgerOutboxPendingGauge = Meter.CreateObservableGauge(
        "lari.ledger.outbox_pending", () => OutboxPending(), unit: "{row}", description: "Usage ledger rows parked in this instance's outbox, waiting for the store");

    private static long _liveHolds;

    /// <summary>Budget holds taken by this process and not yet released (the calls in flight on this replica).</summary>
    public static long LiveHolds => Interlocked.Read(ref _liveHolds);

    /// <summary>
    /// Gauge <c>lari.budget.holds.live</c>: budget holds taken by this instance and not yet released (model calls in flight).
    /// </summary>
    public static readonly ObservableGauge<long> BudgetHoldsLiveGauge = Meter.CreateObservableGauge(
        "lari.budget.holds.live", () => LiveHolds, unit: "{hold}", description: "Budget holds taken by this instance and not yet released (model calls in flight)");

    /// <summary>Calls the hold store refused because they would cross a budget, by <c>unit</c> (<c>tokens</c> or <c>currency</c>).</summary>
    public static readonly Counter<long> BudgetHoldsRefusedCounter = Meter.CreateCounter<long>(
        "lari.budget.holds.refused", unit: "{call}", description: "Calls refused by the budget hold store, by unit (tokens or currency)");

    /// <summary>Holds served by a lower layer because the shared hold store did not answer, by <c>to</c> (<c>durable</c> or <c>local</c>).</summary>
    public static readonly Counter<long> BudgetHoldsFallbackCounter = Meter.CreateCounter<long>(
        "lari.budget.holds.fallback", unit: "{hold}", description: "Budget holds served by a fallback because the shared store did not answer, by destination (durable or local)");

    /// <summary>Hold or release writes of the Redis layer dropped because the mirror queue to the durable store was full.</summary>
    public static readonly Counter<long> BudgetHoldsMirrorDroppedCounter = Meter.CreateCounter<long>(
        "lari.budget.holds.mirror_dropped", unit: "{entry}", description: "Budget hold mirror entries dropped because the queue to the durable store was full");

    /// <summary>Differences the hold reconciler found between Redis and the durable store, by <c>kind</c>.</summary>
    public static readonly Counter<long> BudgetHoldsReconciledCounter = Meter.CreateCounter<long>(
        "lari.budget.holds.reconciled", unit: "{hold}", description: "Differences between the Redis hold layer and the durable hold store repaired by the reconciler, by kind");

    /// <summary>Holds taken and then released because the verification read near the limit found usage another replica had committed.</summary>
    public static readonly Counter<long> BudgetHoldsVerifyRefusedCounter = Meter.CreateCounter<long>(
        "lari.budget.holds.verify_refused", unit: "{call}", description: "Calls refused by the second committed-usage read made near a budget limit");

    /// <summary>Supporting model calls not made because a budget is used up, by <c>purpose</c> (the ledger purpose name).</summary>
    public static readonly Counter<long> SupportingCallsBlockedCounter = Meter.CreateCounter<long>(
        "lari.budget.supporting_blocked", unit: "{call}", description: "Supporting model calls (query expansion, reranking, entity extraction, context summarization) skipped because a budget is used up, by purpose");

    /// <summary>Chat calls whose provider reported no token usage, by <c>provider</c> and <c>model</c>: they are on the ledger with no tokens and no cost.</summary>
    public static readonly Counter<long> ModelUsageUnreportedCounter = Meter.CreateCounter<long>(
        "lari.model.usage_unreported", unit: "{call}", description: "Chat calls whose provider reported no token usage, recorded without tokens or cost, by provider and model");

    /// <summary>Budget checks of supporting model calls that failed (the budget machinery threw), by <c>purpose</c> and <c>outcome</c> (<c>allowed</c> or <c>blocked</c>).</summary>
    public static readonly Counter<long> BudgetCheckFailuresCounter = Meter.CreateCounter<long>(
        "lari.budget.check_failures", unit: "{check}", description: "Budget checks of supporting model calls that failed, by purpose and outcome (allowed or blocked)");

    /// <summary>Counts a failed budget check of a supporting model call and what was done with the call.</summary>
    public static void RecordBudgetCheckFailure(Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, bool blocked)
        => BudgetCheckFailuresCounter.Add(1, new KeyValuePair<string, object?>("purpose", purpose.ToString()), new KeyValuePair<string, object?>("outcome", blocked ? "blocked" : "allowed"));

    /// <summary>
    /// Counts a supporting model call (query expansion, reranking, entity extraction, context summarization) skipped because a budget is used up.
    /// </summary>
    public static void RecordSupportingCallBlocked(Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose)
        => SupportingCallsBlockedCounter.Add(1, new KeyValuePair<string, object?>("purpose", purpose.ToString()));

    /// <summary>Counts a budget hold taken by this instance.</summary>
    public static void RecordHoldTaken() => Interlocked.Increment(ref _liveHolds);

    /// <summary>Counts a budget hold released; the count never goes below 0.</summary>
    public static void RecordHoldReleased()
    {
        if (Interlocked.Decrement(ref _liveHolds) < 0)
        {
            Interlocked.Exchange(ref _liveHolds, 0);
        }
    }

    /// <summary>Counts a budget hold that was refused, by unit.</summary>
    public static void RecordBudgetHoldRefused(string unit)
        => BudgetHoldsRefusedCounter.Add(1, new KeyValuePair<string, object?>("unit", unit));

    private static long _lastDurableHoldFallbackMs;
    private static long _lastLocalHoldFallbackMs;

    /// <param name="to">One of durable or local.</param>
    public static void RecordBudgetHoldFallback(string to)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Interlocked.Exchange(ref to == "local" ? ref _lastLocalHoldFallbackMs : ref _lastDurableHoldFallbackMs, now);
        BudgetHoldsFallbackCounter.Add(1, new KeyValuePair<string, object?>("to", to));
    }

    /// <summary>
    /// When this process last served a budget hold from a fallback (<c>durable</c> or <c>local</c>), so a host can show it on screen;
    /// null when it never did. Other replicas keep their own time.
    /// </summary>
    public static DateTimeOffset? LastBudgetHoldFallback(string to)
    {
        var last = Interlocked.Read(ref to == "local" ? ref _lastLocalHoldFallbackMs : ref _lastDurableHoldFallbackMs);
        return last == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(last);
    }

    /// <param name="outcome">One of parked or lost.</param>
    public static void RecordLedgerWriteFailure(string outcome, Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose? purpose)
        => LedgerWriteFailuresCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("purpose", purpose?.ToString() ?? "unknown"));

    /// <summary>
    /// Failures of the daily usage rollup job, tagged by <c>stage</c> (<c>day</c>: one day could not be built or stored; <c>verify</c>: the
    /// verification pass failed; <c>tenant</c>: a tenant's whole pass failed). A failed day stays unrolled or dirty and is tried again by
    /// the next pass, and readers fall back to the raw rows meanwhile. Never tagged with a tenant or a day.
    /// </summary>
    public static readonly Counter<long> RollupFailuresCounter = Meter.CreateCounter<long>(
        "lari.rollup.failures", unit: "{failure}", description: "Failures of the daily usage rollup job, by stage");

    /// <summary>
    /// Days the rollup job built, tagged by <c>reason</c> (<c>missing</c>: never rolled before; <c>dirty</c>: marked dirty or an older schema;
    /// <c>recent</c>: one of the newest closed days, rolled again on every pass; <c>verification</c>: its row counts no longer matched the raw stores).
    /// </summary>
    public static readonly Counter<long> RollupDaysCounter = Meter.CreateCounter<long>(
        "lari.rollup.days_rolled", unit: "{day}", description: "Days the usage rollup job built, by reason");

    /// <summary>Counts a failure of the usage rollup job, by stage.</summary>
    public static void RecordRollupFailure(string stage)
        => RollupFailuresCounter.Add(1, new KeyValuePair<string, object?>("stage", stage));

    /// <summary>Counts a day built by the usage rollup job, by reason.</summary>
    public static void RecordRollupDay(string reason)
        => RollupDaysCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Raw usage rows the retention deleted, tagged by <c>dataset</c> (<c>ledger</c> or <c>generation</c>).</summary>
    public static readonly Counter<long> RetentionRowsDeletedCounter = Meter.CreateCounter<long>(
        "lari.retention.rows_deleted", unit: "{row}", description: "Raw usage rows deleted by the retention, by dataset");

    /// <summary>UTC days whose raw rows the retention deleted (each one rolled up and exported before).</summary>
    public static readonly Counter<long> RetentionDaysPurgedCounter = Meter.CreateCounter<long>(
        "lari.retention.days_purged", unit: "{day}", description: "UTC days whose raw usage rows the retention deleted");

    /// <summary>
    /// Counts one day purged by the retention, and the raw ledger and generation rows it deleted.
    /// </summary>
    public static void RecordRetention(long ledgerRows, long generationRows)
    {
        RetentionDaysPurgedCounter.Add(1);
        if (ledgerRows > 0) RetentionRowsDeletedCounter.Add(ledgerRows, new KeyValuePair<string, object?>("dataset", "ledger"));
        if (generationRows > 0) RetentionRowsDeletedCounter.Add(generationRows, new KeyValuePair<string, object?>("dataset", "generation"));
    }

    /// <summary>Raw usage rows a retention delete removed beyond the rows it had checked against the rollup and the export.</summary>
    public static readonly Counter<long> RetentionUnseenRowsDeletedCounter = Meter.CreateCounter<long>(
        "lari.retention.unseen_rows_deleted", unit: "{row}", description: "Raw usage rows deleted by the retention that were not in the rollup or the export");

    /// <summary>Counts rows that a retention delete removed without their being checked.</summary>
    public static void RecordRetentionUnseenRows(long rows)
        => RetentionUnseenRowsDeletedCounter.Add(rows);

    /// <summary>Counts a generation usage record, by kind and outcome.</summary>
    public static void RecordGenerationUsage(string kind, string outcome)
        => GenerationUsageCounter.Add(
            1,
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("outcome", outcome));

    // Model calls (every chat provider, one call per model request of the run loop). Labels are provider, model (normalized and
    // capped by ModelMetricLabels) and a fixed vocabulary; run, user and tenant ids are never labels.
    /// <summary>Label value: the call succeeded.</summary>
    public const string ModelOutcomeOk = "ok";
    /// <summary>Label value: the call failed.</summary>
    public const string ModelOutcomeError = "error";
    /// <summary>Label value: the call was cancelled.</summary>
    public const string ModelOutcomeCancelled = "cancelled";

    /// <summary>The <c>lari.model.calls</c> counter (unit <c>{call}</c>). Model calls by provider, model, outcome (ok, error, cancelled) and purpose (chat for the model requests of a run, vision for image analysis).</summary>
    public static readonly Counter<long> ModelCallsCounter = Meter.CreateCounter<long>(
        "lari.model.calls", unit: "{call}", description: "Model calls by provider, model, outcome (ok, error, cancelled) and purpose (chat, vision)");
    /// <summary>The <c>lari.vision.images</c> counter (unit <c>{image}</c>). Images sent to a vision model, with no labels.</summary>
    public static readonly Counter<long> VisionImagesCounter = Meter.CreateCounter<long>(
        "lari.vision.images", unit: "{image}", description: "Images sent to a vision model (no labels)");
    /// <summary>The <c>lari.model.call.duration</c> histogram (unit <c>s</c>). Duration of model calls from the request to the end of the stream.</summary>
    public static readonly Histogram<double> ModelCallDurationHistogram = Meter.CreateHistogram<double>(
        "lari.model.call.duration", unit: "s", description: "Duration of model calls from the request to the end of the stream", advice: Buckets(ModelCallDurationBuckets));
    /// <summary>The <c>lari.model.time_to_first_token</c> histogram (unit <c>s</c>). Time from sending a model request to its first text, reasoning or tool call.</summary>
    public static readonly Histogram<double> ModelTimeToFirstTokenHistogram = Meter.CreateHistogram<double>(
        "lari.model.time_to_first_token", unit: "s", description: "Time from sending a model request to its first text, reasoning or tool call", advice: Buckets(TimeToFirstTokenBuckets));
    /// <summary>The <c>lari.model.tokens</c> counter (unit <c>{token}</c>). Tokens the provider reported, by direction (input, output, cache_read, cache_write, reasoning) and purpose (chat, compaction, embedding, entity_extraction, query_expansion, reranking, memory_graph_extraction, memory_graph_verification).</summary>
    public static readonly Counter<long> ModelTokensCounter = Meter.CreateCounter<long>(
        "lari.model.tokens", unit: "{token}", description: "Tokens the provider reported, by direction (input, output, cache_read, cache_write, reasoning) and purpose (chat, compaction, embedding, entity_extraction, query_expansion, reranking, memory_graph_extraction, memory_graph_verification)");
    /// <summary>The <c>lari.model.cost</c> counter (unit <c>{currency}</c>). Estimated cost of priced model calls in the billing currency (label currency), by purpose (chat, compaction, embedding, entity_extraction, query_expansion, reranking) and agent (<c>unknown</c> for supporting calls).</summary>
    public static readonly Counter<double> ModelCostCounter = Meter.CreateCounter<double>(
        "lari.model.cost", unit: "{currency}", description: "Estimated cost of priced model calls in the billing currency (label currency), by purpose (chat, compaction, embedding, entity_extraction, query_expansion, reranking)");
    /// <summary>The <c>lari.model.unpriced_calls</c> counter (unit <c>{call}</c>). Model calls that reported usage but have no price, so their cost is unknown (not zero).</summary>
    public static readonly Counter<long> ModelUnpricedCallsCounter = Meter.CreateCounter<long>(
        "lari.model.unpriced_calls", unit: "{call}", description: "Model calls that reported usage but have no price, so their cost is unknown (not zero)");
    /// <summary>The <c>lari.generation.cost</c> counter (unit <c>{currency}</c>). Cost of priced image, speech, video and avatar generation calls in the billing currency.</summary>
    public static readonly Counter<double> GenerationCostCounter = Meter.CreateCounter<double>(
        "lari.generation.cost", unit: "{currency}", description: "Cost of priced image, speech, video and avatar generation calls in the billing currency");

    /// <summary>
    /// Context compaction passes of a run, tagged by <c>kind</c> (<c>proactive</c> or <c>reactive</c>) and <c>strategy</c>
    /// (<c>extractive</c> or <c>summarized</c>). Never tagged with a run, user or tenant.
    /// </summary>
    public static readonly Counter<long> ContextCompactionsCounter = Meter.CreateCounter<long>(
        "lari.context.compactions", unit: "{compaction}", description: "Context compaction passes by kind (proactive, reactive) and strategy (extractive, summarized)");

    /// <summary>Counts a context compaction, as reactive or proactive, by strategy.</summary>
    public static void RecordContextCompaction(bool reactive, string strategy)
        => ContextCompactionsCounter.Add(
            1,
            new KeyValuePair<string, object?>("kind", reactive ? "reactive" : "proactive"),
            new KeyValuePair<string, object?>("strategy", strategy));

    /// <summary>Counts the end of a run, by agent name and final status.</summary>
    public static void RecordRunOutcome(string agentName, string status)
        => RunOutcomesCounter.Add(
            1,
            new KeyValuePair<string, object?>("agent", agentName),
            new KeyValuePair<string, object?>("status", status));

    //
    // preview/description-generation counters and durations. Never tagged with
    // document content, prompts, model output, or a tenant id (a tenant is never a metric label). Only the description counter
    // carries a model tag.
    /// <summary>The <c>rag.preview.created</c> counter (unit <c>{preview}</c>). Document previews created.</summary>
    public static readonly Counter<long> RagPreviewCreatedCounter = Meter.CreateCounter<long>(
        "rag.preview.created", unit: "{preview}", description: "Document previews created");
    /// <summary>The <c>rag.preview.failed</c> counter (unit <c>{preview}</c>). Document preview attempts that failed.</summary>
    public static readonly Counter<long> RagPreviewFailedCounter = Meter.CreateCounter<long>(
        "rag.preview.failed", unit: "{preview}", description: "Document preview attempts that failed");
    /// <summary>The <c>rag.preview.duration</c> histogram (unit <c>s</c>). Duration of document preview creation.</summary>
    public static readonly Histogram<double> RagPreviewDurationHistogram = Meter.CreateHistogram<double>(
        "rag.preview.duration", unit: "s", description: "Duration of document preview creation", advice: Buckets(ShortDurationBuckets));
    /// <summary>The <c>rag.metadata.description.generated</c> counter (unit <c>{description}</c>). LLM description suggestions generated.</summary>
    public static readonly Counter<long> RagDescriptionGeneratedCounter = Meter.CreateCounter<long>(
        "rag.metadata.description.generated", unit: "{description}", description: "LLM description suggestions generated");
    /// <summary>The <c>rag.metadata.description.failed</c> counter (unit <c>{description}</c>). LLM description suggestion attempts that failed.</summary>
    public static readonly Counter<long> RagDescriptionFailedCounter = Meter.CreateCounter<long>(
        "rag.metadata.description.failed", unit: "{description}", description: "LLM description suggestion attempts that failed");
    /// <summary>The <c>rag.metadata.description.duration</c> histogram (unit <c>s</c>). Duration of LLM description suggestion calls.</summary>
    public static readonly Histogram<double> RagDescriptionDurationHistogram = Meter.CreateHistogram<double>(
        "rag.metadata.description.duration", unit: "s", description: "Duration of LLM description suggestion calls", advice: Buckets(ShortDurationBuckets));

    // Documents whose ingestion ended Failed because entity extraction failed for a collection that indexes a graph.
    // No tags: a tenant is never a metric label, and never document content or model output.
    /// <summary>The <c>rag.ingest.entity_extraction.failed</c> counter (unit <c>{document}</c>). Document ingestions failed by entity extraction.</summary>
    public static readonly Counter<long> RagEntityExtractionFailedCounter = Meter.CreateCounter<long>(
        "rag.ingest.entity_extraction.failed", unit: "{document}", description: "Document ingestions failed by entity extraction");

    // Recovery worker. No tags.
    /// <summary>The <c>rag.ingest.recovered</c> counter (unit <c>{document}</c>). Documents the recovery worker finished (Ready) after a crash, restart or retry.</summary>
    public static readonly Counter<long> RagIngestRecoveredCounter = Meter.CreateCounter<long>(
        "rag.ingest.recovered", unit: "{document}", description: "Documents the recovery worker finished (Ready) after a crash, restart or retry");

    /// <summary>The <c>rag.ingest.retried</c> counter (unit <c>{attempt}</c>). Failed ingestion attempts scheduled for another attempt by the recovery worker.</summary>
    public static readonly Counter<long> RagIngestRetriedCounter = Meter.CreateCounter<long>(
        "rag.ingest.retried", unit: "{attempt}", description: "Failed ingestion attempts scheduled for another attempt by the recovery worker");

    /// <summary>The <c>rag.ingest.failed_permanent</c> counter (unit <c>{document}</c>). Documents the recovery worker ended Failed (attempts exhausted or a non-retryable error).</summary>
    public static readonly Counter<long> RagIngestFailedPermanentCounter = Meter.CreateCounter<long>(
        "rag.ingest.failed_permanent", unit: "{document}", description: "Documents the recovery worker ended Failed (attempts exhausted or a non-retryable error)");

    // Ingestion outcome of one document: ready, ready_graph_incomplete (indexed, the entity extraction failed) or failed (terminal; a
    // retry that is scheduled is not an outcome yet). No tenant, document or collection label.
    internal static readonly double[] IngestDurationBuckets = [0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800];
    /// <summary>Label value: the document is ready.</summary>
    public const string RagOutcomeReady = "ready";
    /// <summary>Label value: the document is ready but its graph is incomplete.</summary>
    public const string RagOutcomeReadyGraphIncomplete = "ready_graph_incomplete";
    /// <summary>Label value: the ingestion failed.</summary>
    public const string RagOutcomeFailed = "failed";

    /// <summary>The <c>rag.ingest.documents</c> counter (unit <c>{document}</c>). Documents whose ingestion ended, by outcome (ready, ready_graph_incomplete, failed).</summary>
    public static readonly Counter<long> RagIngestDocumentsCounter = Meter.CreateCounter<long>(
        "rag.ingest.documents", unit: "{document}", description: "Documents whose ingestion ended, by outcome (ready, ready_graph_incomplete, failed)");
    /// <summary>The <c>rag.ingest.duration</c> histogram (unit <c>s</c>). Duration of one ingestion attempt that ended with a document outcome.</summary>
    public static readonly Histogram<double> RagIngestDurationHistogram = Meter.CreateHistogram<double>(
        "rag.ingest.duration", unit: "s", description: "Duration of one ingestion attempt that ended with a document outcome", advice: Buckets(IngestDurationBuckets));
    /// <summary>The <c>rag.ingest.chunks</c> counter (unit <c>{chunk}</c>). Chunks written by ingestions that finished.</summary>
    public static readonly Counter<long> RagIngestChunksCounter = Meter.CreateCounter<long>(
        "rag.ingest.chunks", unit: "{chunk}", description: "Chunks written by ingestions that finished");
    /// <summary>The <c>rag.graph.entities</c> counter (unit <c>{entity}</c>). Entities kept by the entity extraction of ingested documents.</summary>
    public static readonly Counter<long> RagGraphEntitiesCounter = Meter.CreateCounter<long>(
        "rag.graph.entities", unit: "{entity}", description: "Entities kept by the entity extraction of ingested documents");

    // Memory graph (lari.memory.graph.*): ids, counts and codes only, never memory text, quotes, entity names or model answers.
    /// <summary>The <c>lari.memory.graph.jobs</c> counter (unit <c>{job}</c>). Memory graph extraction jobs by the state they reached (done, empty, failed, dead, skipped_budget, skipped_disabled).</summary>
    public static readonly Counter<long> MemoryGraphJobsCounter = Meter.CreateCounter<long>(
        "lari.memory.graph.jobs", unit: "{job}", description: "Memory graph extraction jobs by the state they reached (done, empty, failed, dead, skipped_budget, skipped_disabled)");
    /// <summary>The <c>lari.memory.graph.job.duration</c> histogram (unit <c>s</c>). Duration of one memory graph extraction job, model calls included.</summary>
    public static readonly Histogram<double> MemoryGraphJobDurationHistogram = Meter.CreateHistogram<double>(
        "lari.memory.graph.job.duration", unit: "s", description: "Duration of one memory graph extraction job, model calls included", advice: Buckets(ModelCallDurationBuckets));
    /// <summary>The <c>lari.memory.graph.items.dropped</c> counter (unit <c>{item}</c>). Entities and relations the model proposed and the checks dropped, by reason (ungrounded, low_confidence, type, incompatible, negated_or_hypothetical, unverified).</summary>
    public static readonly Counter<long> MemoryGraphItemsDroppedCounter = Meter.CreateCounter<long>(
        "lari.memory.graph.items.dropped", unit: "{item}", description: "Entities and relations the model proposed and the checks dropped, by reason (ungrounded, low_confidence, type, incompatible, negated_or_hypothetical, unverified)");
    /// <summary>The <c>lari.memory.graph.items.persisted</c> counter (unit <c>{item}</c>). Entities and relations written to the memory graph, by kind (entity, relation).</summary>
    public static readonly Counter<long> MemoryGraphItemsPersistedCounter = Meter.CreateCounter<long>(
        "lari.memory.graph.items.persisted", unit: "{item}", description: "Entities and relations written to the memory graph, by kind (entity, relation)");
    /// <summary>The <c>lari.memory.graph.view.requests</c> counter (unit <c>{request}</c>). Memory graph reads by mode (map, entities) and scope (own, other).</summary>
    public static readonly Counter<long> MemoryGraphViewRequestsCounter = Meter.CreateCounter<long>(
        "lari.memory.graph.view.requests", unit: "{request}", description: "Memory graph reads by mode (map, entities) and scope (own, other)");
    /// <summary>The <c>lari.memory.graph.enqueue.errors</c> counter (unit <c>{error}</c>). Saves whose extraction job could not be queued (the save itself succeeded).</summary>
    public static readonly Counter<long> MemoryGraphEnqueueErrorsCounter = Meter.CreateCounter<long>(
        "lari.memory.graph.enqueue.errors", unit: "{error}", description: "Saves whose extraction job could not be queued (the save itself succeeded)");

    private static long _memoryGraphPending;
    private static long _memoryGraphOldestPendingTicks;

    /// <summary>Sets the queue figures the worker read from the job store: the pending count and the creation time of the oldest pending job (null when none).</summary>
    internal static void SetMemoryGraphQueue(int pending, DateTimeOffset? oldestPending)
    {
        Interlocked.Exchange(ref _memoryGraphPending, pending);
        Interlocked.Exchange(ref _memoryGraphOldestPendingTicks, oldestPending?.UtcTicks ?? 0);
    }

    /// <summary>
    /// Gauge <c>lari.memory.graph.queue.depth</c>: memory graph extraction jobs waiting to run, as the worker last read them.
    /// </summary>
    public static readonly ObservableGauge<long> MemoryGraphQueueDepthGauge = Meter.CreateObservableGauge(
        "lari.memory.graph.queue.depth", () => Interlocked.Read(ref _memoryGraphPending), unit: "{job}", description: "Memory graph extraction jobs waiting to run (as the worker last read them)");
    /// <summary>
    /// Gauge <c>lari.memory.graph.queue.oldest_age</c>: age of the oldest waiting memory graph extraction job, in seconds.
    /// </summary>
    public static readonly ObservableGauge<double> MemoryGraphQueueOldestAgeGauge = Meter.CreateObservableGauge(
        "lari.memory.graph.queue.oldest_age",
        () =>
        {
            var ticks = Interlocked.Read(ref _memoryGraphOldestPendingTicks);
            return ticks == 0 ? 0 : Math.Max(0, (DateTimeOffset.UtcNow.UtcTicks - ticks) / (double)TimeSpan.TicksPerSecond);
        },
        unit: "s", description: "Age of the oldest waiting memory graph extraction job (0 when none waits)");

    // Memory vector tier outbox (lari.memory.vector.*): reasons, codes and counts only, never memory text or provider messages.
    /// <summary>The <c>lari.memory.vector.outbox</c> counter (unit <c>{write}</c>). Saves whose vector write was queued instead of made, by reason (provider_error, budget_blocked, store_unavailable, dimension_mismatch, module_not_enabled).</summary>
    public static readonly Counter<long> MemoryVectorOutboxCounter = Meter.CreateCounter<long>(
        "lari.memory.vector.outbox", unit: "{write}", description: "Saves whose vector write was queued instead of made, by reason (provider_error, budget_blocked, store_unavailable, dimension_mismatch, module_not_enabled)");
    /// <summary>The <c>lari.memory.vector.jobs</c> counter (unit <c>{job}</c>). Memory vector jobs by the outcome of one attempt (done, retry, dead, skipped) and kind (write, backfill, reindex).</summary>
    public static readonly Counter<long> MemoryVectorJobsCounter = Meter.CreateCounter<long>(
        "lari.memory.vector.jobs", unit: "{job}", description: "Memory vector jobs by the outcome of one attempt (done, retry, dead, skipped) and kind (write, backfill, reindex)");

    private static long _memoryVectorPending;
    private static long _memoryVectorOldestPendingTicks;

    /// <summary>Sets the vector queue figures the worker read from the job store: the pending count and the creation time of the oldest pending job (null when none).</summary>
    internal static void SetMemoryVectorQueue(int pending, DateTimeOffset? oldestPending)
    {
        Interlocked.Exchange(ref _memoryVectorPending, pending);
        Interlocked.Exchange(ref _memoryVectorOldestPendingTicks, oldestPending?.UtcTicks ?? 0);
    }

    /// <summary>
    /// Gauge <c>lari.memory.vector.queue.pending</c>: memory vector jobs waiting to run, as the worker last read them.
    /// </summary>
    public static readonly ObservableGauge<long> MemoryVectorQueuePendingGauge = Meter.CreateObservableGauge(
        "lari.memory.vector.queue.pending", () => Interlocked.Read(ref _memoryVectorPending), unit: "{job}", description: "Memory vector jobs waiting to run (as the worker last read them)");
    /// <summary>
    /// Gauge <c>lari.memory.vector.queue.oldest_age_seconds</c>: age of the oldest waiting memory vector job.
    /// </summary>
    public static readonly ObservableGauge<double> MemoryVectorQueueOldestAgeGauge = Meter.CreateObservableGauge(
        "lari.memory.vector.queue.oldest_age_seconds",
        () =>
        {
            var ticks = Interlocked.Read(ref _memoryVectorOldestPendingTicks);
            return ticks == 0 ? 0 : Math.Max(0, (DateTimeOffset.UtcNow.UtcTicks - ticks) / (double)TimeSpan.TicksPerSecond);
        },
        unit: "s", description: "Age of the oldest waiting memory vector job (0 when none waits)");

    // Memory re-embedding and backfill runs (lari.memory.reindex.*): counts only, no tenant (a per-tenant progress gauge would be unbounded).
    private static long _memoryReindexActive;

    /// <summary>Sets how many runs (all tenants) are Pending or Running, as the service last read them.</summary>
    internal static void SetMemoryReindexActive(int active) => Interlocked.Exchange(ref _memoryReindexActive, active);

    /// <summary>
    /// Gauge <c>lari.memory.reindex.active</c>: memory re-embedding and backfill runs that are pending or running, as the service last read them.
    /// </summary>
    public static readonly ObservableGauge<long> MemoryReindexActiveGauge = Meter.CreateObservableGauge(
        "lari.memory.reindex.active", () => Interlocked.Read(ref _memoryReindexActive), unit: "{run}", description: "Memory re-embedding and backfill runs that are pending or running (as the service last read them)");
    /// <summary>The <c>lari.memory.reindex.completed</c> counter (unit <c>{run}</c>). Memory re-embedding and backfill runs that ended, by outcome (completed, cancelled, failed) and mode (reindex, backfill).</summary>
    public static readonly Counter<long> MemoryReindexCompletedCounter = Meter.CreateCounter<long>(
        "lari.memory.reindex.completed", unit: "{run}", description: "Memory re-embedding and backfill runs that ended, by outcome (completed, cancelled, failed) and mode (reindex, backfill)");

    // Long-term memory: operation is search, write or delete; outcome is ok or error. No tenant, user or agent label.
    /// <summary>The <c>lari.memory.operations</c> counter (unit <c>{operation}</c>). Long-term memory operations by operation (search, write, delete) and outcome (ok, error).</summary>
    public static readonly Counter<long> MemoryOperationsCounter = Meter.CreateCounter<long>(
        "lari.memory.operations", unit: "{operation}", description: "Long-term memory operations by operation (search, write, delete) and outcome (ok, error)");
    /// <summary>The <c>lari.memory.search.duration</c> histogram (unit <c>s</c>). Duration of long-term memory searches.</summary>
    public static readonly Histogram<double> MemorySearchDurationHistogram = Meter.CreateHistogram<double>(
        "lari.memory.search.duration", unit: "s", description: "Duration of long-term memory searches", advice: Buckets(ShortDurationBuckets));

    /// <summary>The <c>lari.memory.recall.duration</c> histogram (unit <c>s</c>). Duration of one stage of a memory search (config, tiers, rank, graph, rerank).</summary>
    public static readonly Histogram<double> MemoryRecallStageHistogram = Meter.CreateHistogram<double>(
        "lari.memory.recall.duration", unit: "s", description: "Duration of the stages of a long-term memory search, by stage (config, tiers, rank, graph, rerank)", advice: Buckets(ShortDurationBuckets));

    /// <summary>
    /// Starts the span <c>memory.recall.{stage}</c> and, on dispose, records <c>lari.memory.recall.duration</c>. The stage is one of
    /// <c>config</c>, <c>tiers</c>, <c>rank</c>, <c>graph</c> and <c>rerank</c>.
    /// </summary>
    internal static MemoryRecallStage BeginMemoryRecallStage(string stage)
        => new(stage, ActivitySource.StartActivity($"memory.recall.{stage}", ActivityKind.Internal), Stopwatch.GetTimestamp());

    internal readonly struct MemoryRecallStage(string stage, Activity? activity, long started) : IDisposable
    {
        public void Dispose()
        {
            MemoryRecallStageHistogram.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("stage", stage));
            activity?.Dispose();
        }
    }

    // Memory retrieval quality signals. Closed vocabularies only; no tenant, user, agent, query or memory text.
    /// <summary>The <c>lari.memory.rerank</c> counter (unit <c>{search}</c>). Memory searches by rerank outcome (applied, failed, unavailable, blocked, skipped).</summary>
    public static readonly Counter<long> MemoryRerankCounter = Meter.CreateCounter<long>(
        "lari.memory.rerank", unit: "{search}", description: "Memory searches by rerank outcome (applied, failed, unavailable, blocked, skipped)");
    /// <summary>The <c>lari.memory.ranking.strategy</c> counter (unit <c>{search}</c>). Memory searches by the ranking strategy that ran.</summary>
    public static readonly Counter<long> MemoryRankingStrategyCounter = Meter.CreateCounter<long>(
        "lari.memory.ranking.strategy", unit: "{search}", description: "Memory searches by the ranking strategy that ran");
    /// <summary>The <c>lari.memory.ranking.degraded</c> counter (unit <c>{search}</c>). Memory searches that ran another strategy than the policy asked for, by requested and resolved strategy and the reason.</summary>
    public static readonly Counter<long> MemoryRankingDegradedCounter = Meter.CreateCounter<long>(
        "lari.memory.ranking.degraded", unit: "{search}", description: "Memory searches that ran another strategy than the policy asked for, by requested and resolved strategy and the reason");
    /// <summary>The <c>lari.memory.tier.errors</c> counter (unit <c>{error}</c>). Memory tier failures by tier (fulltext, vector, graph) and operation (search, write, delete).</summary>
    public static readonly Counter<long> MemoryTierErrorsCounter = Meter.CreateCounter<long>(
        "lari.memory.tier.errors", unit: "{error}", description: "Memory tier failures by tier (fulltext, vector, graph) and operation (search, write, delete)");
    /// <summary>The <c>lari.memory.search.empty</c> counter (unit <c>{search}</c>). Memory searches that returned no memory.</summary>
    public static readonly Counter<long> MemoryEmptySearchesCounter = Meter.CreateCounter<long>(
        "lari.memory.search.empty", unit: "{search}", description: "Memory searches that returned no memory");
    /// <summary>The <c>lari.memory.search.results</c> histogram (unit <c>{memory}</c>). Number of memories a search returned.</summary>
    public static readonly Histogram<long> MemorySearchResultsHistogram = Meter.CreateHistogram<long>(
        "lari.memory.search.results", unit: "{memory}", description: "Number of memories a search returned");
    /// <summary>The <c>lari.memory.autoinject</c> counter (unit <c>{run}</c>). Automatic memory recalls at run start by outcome (injected, empty, skipped, no_terms, error).</summary>
    public static readonly Counter<long> MemoryAutoInjectCounter = Meter.CreateCounter<long>(
        "lari.memory.autoinject", unit: "{run}", description: "Automatic memory recalls at run start by outcome (injected, empty, skipped, no_terms, error)");
    /// <summary>The <c>lari.rag.vectorstore.refused</c> counter (unit <c>{resolution}</c>). Calls refused because the vector store module the tenant chose had no factory or no configuration, by <c>reason</c> (no_factory, no_config).</summary>
    public static readonly Counter<long> VectorStoreRefusedCounter = Meter.CreateCounter<long>(
        "lari.rag.vectorstore.refused", unit: "{resolution}", description: "Vector store resolutions refused because the tenant module had no factory or no configuration");
    /// <summary>The <c>lari.memory.autoinject.tokens</c> histogram (unit <c>{token}</c>). Estimated tokens (characters divided by four) of the recalled-memory block that was injected.</summary>
    public static readonly Histogram<long> MemoryAutoInjectTokensHistogram = Meter.CreateHistogram<long>(
        "lari.memory.autoinject.tokens", unit: "{token}", description: "Estimated tokens (characters divided by four) of the recalled-memory block that was injected");

    // Evaluation runs. Every measurement carries eval=true so dashboards and alerts can tell test traffic from user traffic; no tenant, case or text is a label.
    internal static readonly double[] EvalCaseDurationBuckets = [1, 5, 10, 20, 30, 60, 90, 120, 180, 300];
    /// <summary>The <c>lari.evals.jobs</c> counter (unit <c>{job}</c>). Eval jobs that ended, by outcome (completed, failed, cancelled, budget_exceeded); always tagged <c>eval=true</c>.</summary>
    public static readonly Counter<long> EvalJobsCounter = Meter.CreateCounter<long>(
        "lari.evals.jobs", unit: "{job}", description: "Eval jobs that ended, by outcome (completed, failed, cancelled, budget_exceeded)");
    /// <summary>The <c>lari.evals.case.duration</c> histogram (unit <c>s</c>). Time one eval case took in one round, by outcome (passed, failed, error); always tagged <c>eval=true</c>.</summary>
    public static readonly Histogram<double> EvalCaseDurationHistogram = Meter.CreateHistogram<double>(
        "lari.evals.case.duration", unit: "s", description: "Time one eval case took in one round, by outcome (passed, failed, error)", advice: Buckets(EvalCaseDurationBuckets));
    /// <summary>The <c>lari.evals.cost</c> counter (unit <c>{currency}</c>). Estimated cost of eval cases in USD; always tagged <c>eval=true</c>.</summary>
    public static readonly Counter<double> EvalCostCounter = Meter.CreateCounter<double>(
        "lari.evals.cost", unit: "{currency}", description: "Estimated cost of eval cases in USD");

    // Sign-in attempts: success, failed or locked. Never the user name.
    /// <summary>The <c>lari.auth.login</c> counter (unit <c>{attempt}</c>). Sign-in attempts by outcome (success, failed, locked).</summary>
    public static readonly Counter<long> AuthLoginCounter = Meter.CreateCounter<long>(
        "lari.auth.login", unit: "{attempt}", description: "Sign-in attempts by outcome (success, failed, locked)");

    // Access profiles: a membership held a profile id that no longer resolves (a deleted profile, only through a race). No tenant, user or profile label.
    /// <summary>The <c>lari.access.unknown_profile</c> counter (unit <c>{profile}</c>). Memberships that referenced an access profile that does not resolve (it contributes nothing).</summary>
    public static readonly Counter<long> AccessUnknownProfileCounter = Meter.CreateCounter<long>(
        "lari.access.unknown_profile", unit: "{profile}", description: "Memberships that referenced an access profile that does not resolve (it contributes nothing)");

    // Access cache. Closed vocabularies only; no tenant, user or profile label.
    /// <summary>The <c>lari.access.cache.requests</c> counter (unit <c>{request}</c>). Effective-access lookups by layer (l1, l2, store) and outcome (hit, miss).</summary>
    public static readonly Counter<long> AccessCacheRequestsCounter = Meter.CreateCounter<long>(
        "lari.access.cache.requests", unit: "{request}", description: "Effective-access lookups by layer (l1, l2, store) and outcome (hit, miss)");
    /// <summary>The <c>lari.access.cache.invalidations</c> counter (unit <c>{invalidation}</c>). Access invalidations by reason (profile, membership, account, tenant).</summary>
    public static readonly Counter<long> AccessCacheInvalidationsCounter = Meter.CreateCounter<long>(
        "lari.access.cache.invalidations", unit: "{invalidation}", description: "Access invalidations by reason (profile, membership, account, tenant)");
    /// <summary>The <c>lari.access.cache.invalidation_failures</c> counter (unit <c>{failure}</c>). Invalidations the shared layer could not take (the double-fault counter; alert on a rise).</summary>
    public static readonly Counter<long> AccessCacheInvalidationFailuresCounter = Meter.CreateCounter<long>(
        "lari.access.cache.invalidation_failures", unit: "{failure}", description: "Invalidations the shared layer could not take (the double-fault counter; alert on a rise)");
    /// <summary>The <c>lari.access.cache.fallback</c> counter (unit <c>{call}</c>). Shared-layer calls that failed or were skipped because the circuit is open, by operation (get, populate, invalidate); the stores answered.</summary>
    public static readonly Counter<long> AccessCacheFallbackCounter = Meter.CreateCounter<long>(
        "lari.access.cache.fallback", unit: "{call}", description: "Shared-layer calls that failed or were skipped because the circuit is open, by operation (get, populate, invalidate); the stores answered");
    /// <summary>The <c>lari.access.cache.populate_skipped</c> counter (unit <c>{entry}</c>). Entries not written to the cache, by reason (pressure, epoch_changed).</summary>
    public static readonly Counter<long> AccessCachePopulateSkippedCounter = Meter.CreateCounter<long>(
        "lari.access.cache.populate_skipped", unit: "{entry}", description: "Entries not written to the cache, by reason (pressure, epoch_changed)");
    /// <summary>The <c>lari.access.cache.tamper</c> counter (unit <c>{entry}</c>). Cached values that failed their integrity check or did not match the request (treated as a miss).</summary>
    public static readonly Counter<long> AccessCacheTamperCounter = Meter.CreateCounter<long>(
        "lari.access.cache.tamper", unit: "{entry}", description: "Cached values that failed their integrity check or did not match the request (treated as a miss)");
    /// <summary>The <c>lari.access.cache.epoch_regressions</c> counter (unit <c>{regression}</c>). Times the shared layer answered with a tenant epoch older than one already seen (a flushed or restored Redis); the cache recovered by moving the epoch past the old one.</summary>
    public static readonly Counter<long> AccessCacheEpochRegressionsCounter = Meter.CreateCounter<long>(
        "lari.access.cache.epoch_regressions", unit: "{regression}", description: "Times the shared layer answered with a tenant epoch older than one already seen (a flushed or restored Redis); the cache recovered by moving the epoch past the old one");
    // Security audit: an entry that could not be written after the change it describes was committed. No tenant, user or action label.
    /// <summary>The <c>lari.security.audit.write_failures</c> counter (unit <c>{entry}</c>). Security audit entries that could not be written after their change was committed (retried first; the change stands and the failure is logged at error level).</summary>
    public static readonly Counter<long> SecurityAuditWriteFailuresCounter = Meter.CreateCounter<long>(
        "lari.security.audit.write_failures", unit: "{entry}", description: "Security audit entries that could not be written after their change was committed (retried first; the change stands and the failure is logged at error level)");
    /// <summary>The <c>lari.access.cache.resolve.duration</c> histogram (unit <c>ms</c>). Duration of an effective-access lookup by source (l1, l2, store).</summary>
    public static readonly Histogram<double> AccessCacheResolveDurationHistogram = Meter.CreateHistogram<double>(
        "lari.access.cache.resolve.duration", unit: "ms", description: "Duration of an effective-access lookup by source (l1, l2, store)");
    /// <summary>Set by the running access cache: the number of entries in its in-process layer.</summary>
    public static volatile Func<int>? AccessCacheL1EntriesProvider;
    /// <summary>
    /// Gauge <c>lari.access.cache.l1.entries</c>: entries in the in-process layer of the access cache.
    /// </summary>
    public static readonly ObservableGauge<int> AccessCacheL1EntriesGauge = Meter.CreateObservableGauge(
        "lari.access.cache.l1.entries", () => AccessCacheL1EntriesProvider?.Invoke() ?? 0, unit: "{entry}", description: "Entries in the in-process layer of the access cache");

    // Runs and tools. The failure reason is a closed vocabulary; the tool label is capped like lari.tool.invocations.
    /// <summary>The <c>lari.tool.duration</c> histogram (unit <c>s</c>). Duration of tool calls by tool (capped) and outcome.</summary>
    public static readonly Histogram<double> ToolDurationHistogram = Meter.CreateHistogram<double>(
        "lari.tool.duration", unit: "s", description: "Duration of tool calls by tool (capped) and outcome", advice: Buckets(ShortDurationBuckets));
    /// <summary>The <c>lari.agent.delegation_depth</c> histogram (unit <c>{level}</c>). Delegation depth of runs when they start (0 is a run started by a person).</summary>
    public static readonly Histogram<long> DelegationDepthHistogram = Meter.CreateHistogram<long>(
        "lari.agent.delegation_depth", unit: "{level}", description: "Delegation depth of runs when they start (0 is a run started by a person)", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [0, 1, 2, 3, 4, 5, 6, 7, 8] });
    /// <summary>The <c>lari.agent.run_failures</c> counter (unit <c>{run}</c>). Runs that ended failed or that the system cancelled, by reason (provider_not_configured, budget_exceeded, provider_error, tool_error, timeout, cancelled_by_system, other).</summary>
    public static readonly Counter<long> RunFailuresCounter = Meter.CreateCounter<long>(
        "lari.agent.run_failures", unit: "{run}", description: "Runs that ended failed or that the system cancelled, by reason (provider_not_configured, budget_exceeded, provider_error, tool_error, timeout, cancelled_by_system, other)");

    // CLI agent attempts. Dimensions are limited to the execution kind and a fixed outcome vocabulary so that
    // cardinality stays bounded; run, tenant and user identifiers never become labels.
    /// <summary>The <c>lari.cli.attempts</c> counter (unit <c>{attempt}</c>). CLI agent attempts by execution kind and outcome.</summary>
    public static readonly Counter<long> CliAttemptsCounter = Meter.CreateCounter<long>(
        "lari.cli.attempts", unit: "{attempt}", description: "CLI agent attempts by execution kind and outcome");
    /// <summary>The <c>lari.cli.attempt_duration</c> histogram (unit <c>s</c>). Wall-clock duration of CLI agent attempts.</summary>
    public static readonly Histogram<double> CliAttemptDurationHistogram = Meter.CreateHistogram<double>(
        "lari.cli.attempt_duration", unit: "s", description: "Wall-clock duration of CLI agent attempts", advice: Buckets(CliDurationBuckets));
    /// <summary>The <c>lari.cli.first_text</c> histogram (unit <c>s</c>). Time from attempt start to the first text a CLI produced.</summary>
    public static readonly Histogram<double> CliFirstTextHistogram = Meter.CreateHistogram<double>(
        "lari.cli.first_text", unit: "s", description: "Time from attempt start to the first text a CLI produced", advice: Buckets(ShortDurationBuckets));
    /// <summary>The <c>lari.cli.bridge_calls</c> counter (unit <c>{call}</c>). Tool calls a CLI made through the MCP bridge, by outcome.</summary>
    public static readonly Counter<long> CliBridgeCallsCounter = Meter.CreateCounter<long>(
        "lari.cli.bridge_calls", unit: "{call}", description: "Tool calls a CLI made through the MCP bridge, by outcome");

    /// <summary>The <c>lari.cli.resume</c> counter (unit <c>{attempt}</c>). CLI attempts that could keep an external session, by execution kind and outcome.</summary>
    public static readonly Counter<long> CliResumeCounter = Meter.CreateCounter<long>(
        "lari.cli.resume", unit: "{attempt}", description: "CLI attempts that could keep an external session, by execution kind and outcome");

    /// <summary>The <c>lari.cli.gateway_requests</c> counter (unit <c>{request}</c>). Requests the CLI metering gateway handled, by execution kind and outcome.</summary>
    public static readonly Counter<long> CliGatewayRequestsCounter = Meter.CreateCounter<long>(
        "lari.cli.gateway_requests", unit: "{request}", description: "Requests the CLI metering gateway handled, by execution kind and outcome");

    /// <param name="outcome">One of forwarded, refused_budget, refused_auth, refused_request (unknown path or body too large) or upstream_error.</param>
    public static void RecordCliGatewayRequest(string executionKind, string outcome)
        => CliGatewayRequestsCounter.Add(1, new KeyValuePair<string, object?>("kind", executionKind), new KeyValuePair<string, object?>("outcome", outcome));

    /// <param name="outcome">One of completed, failed, cancelled, refused, budget_exceeded, timed_out.</param>
    public static void RecordCliAttempt(string executionKind, string outcome, double? durationSeconds = null)
    {
        CliAttemptsCounter.Add(1, new KeyValuePair<string, object?>("kind", executionKind), new KeyValuePair<string, object?>("outcome", outcome));
        if (durationSeconds is { } seconds)
            CliAttemptDurationHistogram.Record(seconds, new KeyValuePair<string, object?>("kind", executionKind));
    }

    /// <param name="outcome">One of started (a new session), resumed, refused (an existing session was not usable) or busy (another attempt holds it).</param>
    public static void RecordCliResume(string executionKind, string outcome)
        => CliResumeCounter.Add(1, new KeyValuePair<string, object?>("kind", executionKind), new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>
    /// Records the seconds a command-line execution took to produce its first text, by execution kind.
    /// </summary>
    public static void RecordCliFirstText(string executionKind, double seconds)
        => CliFirstTextHistogram.Record(seconds, new KeyValuePair<string, object?>("kind", executionKind));

    /// <summary>Counts a call from the command-line tool bridge, as an error or not.</summary>
    public static void RecordCliBridgeCall(bool isError)
        => CliBridgeCallsCounter.Add(1, new KeyValuePair<string, object?>("outcome", isError ? "error" : "ok"));

    private static volatile bool _useGenAiSpanNames =
        AppContext.TryGetSwitch("Lari.Observability.GenAiSpanNames", out var genAiSpanNames) && genAiSpanNames;

    /// <summary>Overrides <see cref="UseGenAiSpanNames"/> for the current asynchronous flow only (tests).</summary>
    internal static readonly AsyncLocal<bool?> GenAiSpanNamesOverride = new();

    /// <summary>
    /// Names agent and tool spans as the OpenTelemetry GenAI conventions do (<c>invoke_agent {agent}</c> and
    /// <c>execute_tool {tool}</c>) instead of <c>AgentRun</c> and <c>ToolCall</c>. False by default: saved queries match the
    /// names. Set it at start-up, or with the <c>Lari.Observability.GenAiSpanNames</c> AppContext switch. The <c>gen_ai.*</c> and
    /// <c>lari.*</c> attributes are set either way.
    /// </summary>
    public static bool UseGenAiSpanNames
    {
        get => GenAiSpanNamesOverride.Value ?? _useGenAiSpanNames;
        set => _useGenAiSpanNames = value;
    }

    private static Activity? StartAgentSpan(string agentName)
    {
        var activity = ActivitySource.StartActivity(UseGenAiSpanNames ? $"invoke_agent {agentName}" : "AgentRun", ActivityKind.Internal);
        activity?.SetTag("gen_ai.operation.name", "invoke_agent");
        activity?.SetTag("gen_ai.agent.name", agentName);
        return activity;
    }

    /// <summary>Starts the <c>AgentRun</c> activity of a run (see <see cref="UseGenAiSpanNames"/>); <c>null</c> when nothing listens.</summary>
    public static Activity? StartAgentRun(string agentName, string runId, string? sessionId = null)
    {
        var activity = StartAgentSpan(agentName);
        activity?.SetTag("lari.agent.name", agentName);
        activity?.SetTag("lari.run.id", runId);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            // On spans only: a session id is unbounded, so it is never a metric label.
            activity?.SetTag("lari.session.id", sessionId);
        }

        AgentRunsCounter.Add(1, new KeyValuePair<string, object?>("agent", agentName));
        return activity;
    }

    /// <summary>
    /// Starts the <c>AgentRun</c> span of a run that continues after a pause (an approval or a finished child). It is a
    /// new span of the same run and does not count a new run.
    /// </summary>
    public static Activity? StartResumedAgentRun(string agentName, string runId, string? sessionId = null)
    {
        var activity = StartAgentSpan(agentName);
        activity?.SetTag("lari.agent.name", agentName);
        activity?.SetTag("lari.run.id", runId);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            activity?.SetTag("lari.session.id", sessionId);
        }

        activity?.SetTag("lari.run.resumed", true);
        return activity;
    }

    /// <summary>
    /// Starts the <c>AgentDelegation</c> span: the child of the parent run's span (the explicit
    /// <paramref name="parent"/>, otherwise the ambient activity) and the parent of the child run's <c>AgentRun</c>.
    /// Tags carry ids only, never the task or any content.
    /// </summary>
    public static Activity? StartDelegation(string parentRunId, string childRunId, string targetAgentId, string callId, Activity? parent = null)
    {
        var activity = parent is null
            ? ActivitySource.StartActivity("AgentDelegation", ActivityKind.Internal)
            : ActivitySource.StartActivity("AgentDelegation", ActivityKind.Internal, parent.Context);
        activity?.SetTag("lari.run.parent_id", parentRunId);
        activity?.SetTag("lari.run.child_id", childRunId);
        activity?.SetTag("lari.delegation.target_agent_id", targetAgentId);
        activity?.SetTag("lari.tool.call_id", callId);
        return activity;
    }

    /// <summary>
    /// Runs every step of <paramref name="source"/> with <paramref name="activity"/> as the current activity. The ambient
    /// activity is lost whenever an iterator yields (the next step runs in the caller's context), so a run's spans
    /// would otherwise start as roots. A <c>null</c> activity (no listener) returns the source unchanged.
    /// </summary>
    internal static IAsyncEnumerable<T> WithCurrentActivity<T>(Activity? activity, IAsyncEnumerable<T> source)
        => activity is null ? source : RunWithCurrentActivity(activity, source);

    private static async IAsyncEnumerable<T> RunWithCurrentActivity<T>(Activity activity, IAsyncEnumerable<T> source)
    {
        await using var enumerator = source.GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            bool hasNext;
            try
            {
                Activity.Current = activity;
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failure that leaves the loop ends the run as failed. No message: it can hold provider or tool output.
                activity.SetStatus(ActivityStatusCode.Error);
                throw;
            }

            if (!hasNext)
            {
                yield break;
            }

            yield return enumerator.Current;
        }
    }

    /// <summary>
    /// Starts the <c>ToolCall</c> span of a call. Counting is separate (<see cref="RecordToolInvocation"/>), because a call
    /// that never runs (invalid arguments, denied, not visible, rejected) has an outcome too.
    /// </summary>
    public static Activity? StartToolCall(string toolName, string callId)
    {
        // The agent of the run span this call happens under.
        var agentName = Activity.Current?.GetTagItem("lari.agent.name");
        var activity = ActivitySource.StartActivity(UseGenAiSpanNames ? $"execute_tool {toolName}" : "ToolCall", ActivityKind.Internal);
        activity?.SetTag("gen_ai.operation.name", "execute_tool");
        activity?.SetTag("gen_ai.tool.name", toolName);
        activity?.SetTag("gen_ai.tool.call.id", callId);
        if (agentName is not null)
        {
            activity?.SetTag("gen_ai.agent.name", agentName);
        }

        activity?.SetTag("lari.tool.name", toolName);
        activity?.SetTag("lari.tool.call_id", callId);
        return activity;
    }

    /// <summary>Marks a tool span as failed with a fixed error code (status Error plus <c>lari.error_code</c>); never a message or an argument.</summary>
    public static void FailToolCall(Activity? activity, string errorCode)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error, errorCode);
        activity.SetTag("lari.error_code", errorCode);
    }

    /// <summary>Label value: the tool ran and returned a result.</summary>
    public const string ToolOutcomeOk = "ok";
    /// <summary>Label value: the tool failed.</summary>
    public const string ToolOutcomeError = "error";
    /// <summary>Label value: the arguments were invalid.</summary>
    public const string ToolOutcomeInvalidArguments = "invalid_arguments";
    /// <summary>Label value: the call was denied.</summary>
    public const string ToolOutcomeDenied = "denied";
    /// <summary>Label value: the call was rejected by a person.</summary>
    public const string ToolOutcomeRejected = "rejected";
    /// <summary>Label value: the call was refused by a limit.</summary>
    public const string ToolOutcomeLimited = "limited";
    /// <summary>Label value: the tool is not visible to the agent.</summary>
    public const string ToolOutcomeNotVisible = "not_visible";

    internal static readonly ToolMetricLabels ToolLabels = new();

    /// <summary>
    /// Counts one tool call of the run loop at the point its outcome is known, tagged by <c>tool</c> (capped by
    /// <see cref="ToolMetricLabels"/>) and <c>outcome</c>: <c>ok</c>, <c>error</c>, <c>invalid_arguments</c>, <c>denied</c>,
    /// <c>rejected</c> (the approval was rejected), <c>limited</c> or <c>not_visible</c>. A call that pauses the run for an approval is
    /// counted when it is decided (<c>ok</c>, <c>error</c> or <c>rejected</c>), not when it pauses.
    /// </summary>
    public static void RecordToolInvocation(string toolName, string outcome, TimeSpan? duration = null)
    {
        var tool = ToolLabels.Tool(toolName, admitNew: outcome != ToolOutcomeNotVisible);
        ToolInvocationsCounter.Add(
            1,
            new KeyValuePair<string, object?>("tool", tool),
            new KeyValuePair<string, object?>("outcome", outcome));
        if (duration is { } elapsed)
        {
            // Only a call that ran has a duration: one that was refused before it ran has none.
            ToolDurationHistogram.Record(
                elapsed.TotalSeconds,
                new KeyValuePair<string, object?>("tool", tool),
                new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    /// <summary>The session a run belongs to for tracing: its own session, else the workspace session it descends from; null when neither.</summary>
    public static string? ResolveSessionId(string? sessionId, string? workspaceSessionId)
        => !string.IsNullOrWhiteSpace(sessionId) ? sessionId : string.IsNullOrWhiteSpace(workspaceSessionId) ? null : workspaceSessionId;
}
