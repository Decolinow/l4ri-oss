using System.Text.Json;

namespace Lari.Samples.LgpdScan;

/// <summary>The indicative LGPD reference and severity of one category (from <c>data/lgpd-mapping.json</c>).</summary>
/// <param name="Reference">For example <c>Art. 5, I</c>.</param>
/// <param name="Severity"><c>low</c>, <c>medium</c>, <c>high</c> or <c>critical</c>.</param>
/// <param name="Note">One line that says why.</param>
public sealed record MappingEntry(string Reference, string Severity, string Note);

/// <summary>The mapping file: an editable, indicative table, never a legal determination.</summary>
public sealed class LgpdMapping
{
    /// <summary>The severities the report knows, lowest first.</summary>
    public static IReadOnlyList<string> Severities { get; } = ["low", "medium", "high", "critical"];

    /// <summary>The version label of the mapping.</summary>
    public required string Version { get; init; }

    /// <summary>The text printed in the report: indicative, not legal advice.</summary>
    public required string Note { get; init; }

    /// <summary>Entry per category.</summary>
    public required IReadOnlyDictionary<string, MappingEntry> Classes { get; init; }

    /// <summary>Provisions the report names as relevant to next steps.</summary>
    public required IReadOnlyList<string> NextSteps { get; init; }

    /// <summary>Reads the file; a missing category or an unknown severity throws.</summary>
    public static LgpdMapping Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var classes = root.GetProperty("classes").EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => new MappingEntry(
                    property.Value.GetProperty("reference").GetString() ?? string.Empty,
                    property.Value.GetProperty("severity").GetString() ?? string.Empty,
                    property.Value.GetProperty("note").GetString() ?? string.Empty),
                StringComparer.Ordinal);
        foreach (var category in PersonalDataDetector.Categories)
        {
            if (!classes.TryGetValue(category, out var entry) || !Severities.Contains(entry.Severity))
            {
                throw new InvalidDataException($"The mapping has no valid entry for '{category}'.");
            }
        }

        return new LgpdMapping
        {
            Version = root.GetProperty("version").GetString() ?? string.Empty,
            Note = root.GetProperty("note").GetString() ?? string.Empty,
            Classes = classes,
            NextSteps = root.GetProperty("nextSteps").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList()
        };
    }

    /// <summary>The distinct references of the categories.</summary>
    public IReadOnlyList<string> References => Classes.Values.Select(entry => entry.Reference).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>One reported finding: where it is, what it is, how sure the agent is and what the mapping says about it.</summary>
public sealed record Finding(
    string File,
    int ChunkIndex,
    string? Section,
    string? Page,
    int OffsetStart,
    int OffsetEnd,
    string Category,
    string Tier,
    int Ordinal,
    double Confidence,
    string Severity,
    string LgpdReference,
    string Excerpt,
    string Rationale);

/// <summary>
/// Collects what <c>report_finding</c> accepted. The typed result of the scan is read from here and never from model text. A
/// finding is identified by file, category and value (as an ordinal), so a value repeated by chunk overlap is one finding.
/// </summary>
public sealed class FindingCollector
{
    private readonly object _gate = new();
    private readonly Dictionary<(string File, string Category, int Ordinal), Finding> _findings = new();

    /// <summary>Adds a finding unless the same value of the same category in the same file was already reported. Returns whether it was new.</summary>
    public bool TryAdd(Finding finding)
    {
        lock (_gate)
        {
            return _findings.TryAdd((finding.File, finding.Category, finding.Ordinal), finding);
        }
    }

    /// <summary>The findings in file, chunk and offset order.</summary>
    public IReadOnlyList<Finding> Findings
    {
        get
        {
            lock (_gate)
            {
                return _findings.Values
                    .OrderBy(finding => finding.File, StringComparer.Ordinal)
                    .ThenBy(finding => finding.ChunkIndex)
                    .ThenBy(finding => finding.OffsetStart)
                    .ToList();
            }
        }
    }
}
