using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>An answer a person already read, with the verdict the judge should reach.</summary>
public sealed record EvalLabeledExample(string Id, string Rubric, string Input, string Answer, bool ExpectedPass);

/// <summary>How well a judge agrees with the people who labelled the examples.</summary>
/// <param name="RubricVersion">The version of the rubric set the judge was calibrated with, as the caller named it.</param>
/// <param name="Total">How many examples were given.</param>
/// <param name="Judged">How many the judge gave a verdict on.</param>
/// <param name="Unjudged">How many the judge gave none on (it returned nothing or failed in every repeat), or that were not reached because the budget ended.</param>
/// <param name="Agreement">The share of judged examples where the judge agreed with the label.</param>
/// <param name="Kappa">Cohen's kappa of the judge against the labels; <c>null</c> when nothing was judged.</param>
/// <param name="Disagreements">The ids of the examples where the judge and the label differ.</param>
/// <param name="Unstable">The ids of the examples where repeated calls gave different verdicts.</param>
/// <param name="Cost">What the calls cost in USD.</param>
/// <param name="BudgetExceeded">Why the calibration stopped early; <c>null</c> when it ran to the end.</param>
public sealed record EvalJudgeCalibration(
    string RubricVersion,
    int Total,
    int Judged,
    int Unjudged,
    double Agreement,
    double? Kappa,
    IReadOnlyList<string> Disagreements,
    IReadOnlyList<string> Unstable,
    decimal Cost,
    string? BudgetExceeded);

/// <summary>
/// Measures a judge against a labelled set, so a change of judge model or rubric can be checked before it is trusted. Each example can be
/// judged several times: a majority of passes decides (a tie fails), and an example whose repeats differ is listed as unstable.
/// </summary>
public static class EvalJudgeCalibrator
{
    /// <summary>The most repeats per example.</summary>
    public const int MaxRepeats = 5;

    /// <summary>Calibrates the judge. Examples are judged in the given order; no example starts once <paramref name="maxCostUsd"/> is reached.</summary>
    public static async Task<EvalJudgeCalibration> CalibrateAsync(
        IEvalJudge judge,
        IReadOnlyList<EvalLabeledExample> examples,
        string rubricVersion,
        CancellationToken cancellationToken,
        int repeats = 1,
        decimal? maxCostUsd = null)
    {
        ArgumentNullException.ThrowIfNull(judge);
        ArgumentNullException.ThrowIfNull(examples);
        if (repeats is < 1 or > MaxRepeats)
        {
            throw new ArgumentOutOfRangeException(nameof(repeats), $"Repeats must be between 1 and {MaxRepeats}.");
        }

        if (maxCostUsd is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCostUsd), "The cost limit must be positive; leave it unset for no limit.");
        }

        decimal cost = 0;
        int bothYes = 0, onlyJudgeYes = 0, onlyLabelYes = 0, bothNo = 0;
        var disagreements = new List<string>();
        var unstable = new List<string>();
        string? exceeded = null;
        var reached = 0;
        foreach (var example in examples)
        {
            if (maxCostUsd is { } cap && cost >= cap)
            {
                exceeded = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"cost budget of {cap:0.####} USD reached");
                break;
            }

            reached++;
            var passes = 0;
            var verdicts = 0;
            for (var i = 0; i < repeats; i++)
            {
                try
                {
                    var verdict = await judge.JudgeAsync(example.Rubric, example.Input, example.Answer, cancellationToken);
                    if (verdict is null)
                    {
                        continue;
                    }

                    verdicts++;
                    cost += Math.Max(0m, verdict.Cost);
                    if (verdict.Passed)
                    {
                        passes++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failed call is no verdict.
                }
            }

            if (verdicts == 0)
            {
                continue;
            }

            if (passes != 0 && passes != verdicts)
            {
                unstable.Add(example.Id);
            }

            var judgePass = passes * 2 > verdicts;
            if (judgePass == example.ExpectedPass)
            {
                _ = judgePass ? bothYes++ : bothNo++;
            }
            else
            {
                disagreements.Add(example.Id);
                _ = judgePass ? onlyJudgeYes++ : onlyLabelYes++;
            }
        }

        var judged = bothYes + onlyJudgeYes + onlyLabelYes + bothNo;
        return new EvalJudgeCalibration(
            rubricVersion,
            examples.Count,
            judged,
            examples.Count - judged,
            judged == 0 ? 0 : Math.Round((double)(bothYes + bothNo) / judged, 4),
            EvalStatistics.CohenKappa(bothYes, onlyJudgeYes, onlyLabelYes, bothNo),
            disagreements,
            unstable,
            cost,
            exceeded);
    }
}
