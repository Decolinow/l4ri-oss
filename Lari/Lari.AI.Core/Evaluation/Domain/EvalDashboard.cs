namespace Lari.AI.Core.Evaluation.Domain;

/// <summary>How a host version did across the runs made on it.</summary>
public sealed record EvalVersionPoint(string Version, DateTimeOffset FirstRunAt, int Runs, int Executions, double PassRate, decimal MeanCost);

/// <summary>
/// How one case did across the runs of the period. A case that passes sometimes and fails sometimes is flaky.
/// <paramref name="Low"/> and <paramref name="High"/> bound the pass rate with a 95% Wilson interval, so a rate from few executions reads as uncertain.
/// <paramref name="PreviousPassRate"/> is the pass rate of the run before the latest one that ran the case, and <paramref name="Regressed"/> says the latest run did worse.
/// </summary>
public sealed record EvalCasePoint(
    string CaseId, int Executions, double PassRate, bool Flaky, decimal MeanCost,
    double Low = 0, double High = 0, double? PreviousPassRate = null, bool Regressed = false);

/// <summary>How many times a check failed in the period.</summary>
public sealed record EvalFailureCount(string Check, int Count);

/// <summary>A count of ratings under a label.</summary>
public sealed record EvalRatingCount(string Label, int Up, int Down);

/// <summary>What people said about the answers.</summary>
public sealed record EvalFeedbackSummary(
    int Total, int Up, int Down, IReadOnlyList<EvalRatingCount> ByAgent, IReadOnlyList<EvalRatingCount> ByReason, IReadOnlyList<EvalRatingCount> ByWeek);

/// <summary>What the evaluation cost on a day.</summary>
public sealed record EvalCostPoint(DateOnly Day, decimal Cost);

/// <summary>The quality picture of a tenant for a period: eval results next to what people rated.</summary>
public sealed record EvalDashboard(
    DateTimeOffset From,
    DateTimeOffset To,
    int Runs,
    int Executions,
    double PassRate,
    decimal TotalCost,
    IReadOnlyList<EvalVersionPoint> Versions,
    IReadOnlyList<EvalCasePoint> Cases,
    IReadOnlyList<EvalFailureCount> Failures,
    EvalFeedbackSummary Feedback,
    IReadOnlyList<EvalCostPoint> Costs);
