using System.Globalization;
using System.Text.Json;

namespace Lari.Samples.LgpdScan;

/// <summary>One row of the evaluation: counts and the scores of one category (or of everything).</summary>
public sealed record EvaluationRow(string Category, int TruePositives, int FalsePositives, int FalseNegatives)
{
    /// <summary>Share of reported findings that were expected; 1 when nothing was reported and nothing was expected.</summary>
    public double Precision => TruePositives + FalsePositives == 0 ? 1 : (double)TruePositives / (TruePositives + FalsePositives);

    /// <summary>Share of expected findings that were reported; 1 when nothing was expected.</summary>
    public double Recall => TruePositives + FalseNegatives == 0 ? 1 : (double)TruePositives / (TruePositives + FalseNegatives);

    /// <summary>The harmonic mean of precision and recall (0 when both are 0).</summary>
    public double F1 => Precision + Recall == 0 ? 0 : 2 * Precision * Recall / (Precision + Recall);

    /// <summary>A score with two decimals, always with a dot.</summary>
    public static string Format(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>
/// Compares the reported findings with <c>data/expected-findings.json</c>: per file, the expected findings and the decoys by
/// <c>(category, ordinal)</c>, where the ordinal is the position of the value among the distinct values of that category in the file.
/// A reported decoy is a false positive. Offline the scripted agent and the deterministic detector score 1.00 on the fixture; that proves
/// the plumbing and the detector, not a model. In real mode the same evaluator measures a model against the fixture.
/// </summary>
public sealed class Evaluator
{
    private readonly Dictionary<string, HashSet<(string Category, int Ordinal)>> _expected = new(StringComparer.Ordinal);

    private Evaluator(IReadOnlyList<string> values)
    {
        Values = values;
    }

    /// <summary>Every raw value of the fixture; none may appear in any output of a masked scan.</summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>Reads the expectations file.</summary>
    public static Evaluator Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var evaluator = new Evaluator(document.RootElement.GetProperty("values").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList());
        foreach (var file in document.RootElement.GetProperty("files").EnumerateObject())
        {
            evaluator._expected[file.Name] = file.Value.GetProperty("findings").EnumerateArray()
                .Select(item => (item.GetProperty("category").GetString() ?? string.Empty, item.GetProperty("ordinal").GetInt32()))
                .ToHashSet();
        }

        return evaluator;
    }

    /// <summary>The names of the files the expectations cover.</summary>
    public IReadOnlyCollection<string> Files => _expected.Keys;

    /// <summary>Scores every category and the total. A file the scan did not reach (partial scan) is not scored.</summary>
    public IReadOnlyList<EvaluationRow> Evaluate(IReadOnlyList<Finding> reported, IEnumerable<string>? scannedFiles = null)
    {
        var scanned = scannedFiles?.ToHashSet(StringComparer.Ordinal);
        var rows = new List<EvaluationRow>();
        foreach (var category in PersonalDataDetector.Categories)
        {
            int tp = 0, fp = 0, fn = 0;
            foreach (var (file, expected) in _expected)
            {
                if (scanned is not null && !scanned.Contains(file))
                {
                    continue;
                }

                var expectedHere = expected.Where(item => item.Category == category).Select(item => item.Ordinal).ToHashSet();
                var reportedHere = reported.Where(f => f.File == file && f.Category == category).Select(f => f.Ordinal).ToHashSet();
                tp += reportedHere.Count(expectedHere.Contains);
                fp += reportedHere.Count(ordinal => !expectedHere.Contains(ordinal));
                fn += expectedHere.Count(ordinal => !reportedHere.Contains(ordinal));
            }

            // A finding in a file with no expectations is a false positive too.
            fp += reported.Count(f => f.Category == category && !_expected.ContainsKey(f.File));
            rows.Add(new EvaluationRow(category, tp, fp, fn));
        }

        rows.Add(new EvaluationRow("all", rows.Sum(row => row.TruePositives), rows.Sum(row => row.FalsePositives), rows.Sum(row => row.FalseNegatives)));
        return rows;
    }

    /// <summary>True when every category scores F1 = 1.</summary>
    public static bool IsPerfect(IReadOnlyList<EvaluationRow> rows) => rows.All(row => Math.Abs(row.F1 - 1) < 1e-9);
}
