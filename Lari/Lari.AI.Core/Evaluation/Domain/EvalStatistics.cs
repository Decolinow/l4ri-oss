namespace Lari.AI.Core.Evaluation.Domain;

/// <summary>How steady a case is across the rounds of a run.</summary>
public enum EvalStability
{
    /// <summary>The case passed in every round.</summary>
    Stable,

    /// <summary>The case passed in some rounds and failed in others, so one pass proves little.</summary>
    Unstable,

    /// <summary>The case failed in every round.</summary>
    Broken,
}

/// <summary>Small-sample statistics for eval pass rates.</summary>
public static class EvalStatistics
{
    private const double Z = 1.96;
    private const double MaxIntervalWidth = 0.3;
    private const int MaxSuggestedRounds = 100;

    /// <summary>The 95% Wilson score interval of a pass rate; <c>(0, 0)</c> for an empty sample.</summary>
    public static (double Low, double High) Wilson(int passed, int total)
    {
        if (total <= 0)
        {
            return (0, 0);
        }

        var p = (double)passed / total;
        var denominator = 1 + (Z * Z / total);
        var centre = (p + (Z * Z / (2 * total))) / denominator;
        var margin = Z * Math.Sqrt((p * (1 - p) / total) + (Z * Z / (4d * total * total))) / denominator;
        return (Math.Round(Math.Max(0, centre - margin), 4), Math.Round(Math.Min(1, centre + margin), 4));
    }

    /// <summary>
    /// Cohen's kappa of two raters on a yes or no question: how much they agree beyond what chance would give, from -1 to 1. The counts are
    /// the cells of the table of rater A (rows) against rater B (columns). <c>null</c> for an empty table. When chance alone predicts full
    /// agreement (both raters always give the same answer) the result is 1 if they agree and 0 if not.
    /// </summary>
    public static double? CohenKappa(int bothYes, int onlyAYes, int onlyBYes, int bothNo)
    {
        if (bothYes < 0 || onlyAYes < 0 || onlyBYes < 0 || bothNo < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bothYes), "The counts cannot be negative.");
        }

        var n = (double)bothYes + onlyAYes + onlyBYes + bothNo;
        if (n == 0)
        {
            return null;
        }

        var observed = (bothYes + bothNo) / n;
        var aYes = (bothYes + onlyAYes) / n;
        var bYes = (bothYes + onlyBYes) / n;
        var chance = (aYes * bYes) + ((1 - aYes) * (1 - bYes));
        if (chance >= 1)
        {
            return observed >= 1 ? 1 : 0;
        }

        return Math.Round((observed - chance) / (1 - chance), 4);
    }

    /// <summary>Classifies a case from how many of its rounds passed. An empty sample counts as broken.</summary>
    public static EvalStability Classify(int passed, int total)
        => total <= 0 || passed <= 0 ? EvalStability.Broken : passed >= total ? EvalStability.Stable : EvalStability.Unstable;

    /// <summary>
    /// The smallest number of rounds, at least <paramref name="total"/>, for which the Wilson interval at the observed pass rate is no
    /// wider than 0.3. It never exceeds 100.
    /// </summary>
    public static int SuggestedRounds(int passed, int total)
    {
        if (total <= 0)
        {
            return 0;
        }

        var rate = (double)passed / total;
        for (var n = total; n < MaxSuggestedRounds; n++)
        {
            var (low, high) = Wilson((int)Math.Round(rate * n), n);
            if (high - low <= MaxIntervalWidth)
            {
                return n;
            }
        }

        return MaxSuggestedRounds;
    }
}
