using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lari.Samples.LgpdScan;

/// <summary>Writes the scan report as JSON and Markdown. Both are deterministic: no timestamps, no random ids, no raw value.</summary>
public static class ReportWriter
{
    /// <summary>The text every report starts with.</summary>
    public const string Disclaimer =
        "This report is a screening aid, not legal advice and not a compliance determination. The LGPD references are indicative; "
        + "a lawyer or the data protection officer decides. Pattern detection misses personal data written in free text (names, "
        + "descriptions) and flags look-alikes; a model can miss or invent findings; OCR quality varies and only images the parsers "
        + "extract are read (PDF pages are not rendered). The scan cannot prove that a document is free of personal data. "
        + "Excerpts are context with the detected values replaced by placeholders, but they can still contain names: treat this report as sensitive.";

    /// <summary>Builds the report model that both formats are written from.</summary>
    public static IReadOnlyDictionary<string, object?> Build(ScanResult scan)
    {
        var findings = scan.Findings.Findings;
        var bySeverity = LgpdMapping.Severities.Reverse().ToDictionary(severity => severity, severity => findings.Count(f => f.Severity == severity));
        var byReference = findings.GroupBy(f => f.LgpdReference).OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count());
        var byCategory = PersonalDataDetector.Categories.ToDictionary(category => category, category => findings.Count(f => f.Category == category));
        return new Dictionary<string, object?>
        {
            ["tool"] = "Lari.Samples.LgpdScan",
            ["disclaimer"] = Disclaimer,
            ["mappingVersion"] = scan.Mapping.Version,
            ["mappingNote"] = scan.Mapping.Note,
            ["mode"] = scan.Masked ? "masked" : "inline",
            ["partial"] = scan.StoppedReason is not null,
            ["stoppedReason"] = scan.StoppedReason,
            ["summary"] = new Dictionary<string, object?>
            {
                ["files"] = scan.Files.Count,
                ["chunks"] = scan.Store.Chunks.Count,
                ["chunksReviewed"] = scan.ChunksReviewed,
                ["findings"] = findings.Count,
                ["bySeverity"] = bySeverity,
                ["byReference"] = byReference,
                ["byCategory"] = byCategory
            },
            ["findings"] = findings.Select((finding, index) => new Dictionary<string, object?>
            {
                ["id"] = $"f{index + 1:000}",
                ["file"] = finding.File,
                ["chunk"] = finding.ChunkIndex,
                ["section"] = finding.Section,
                ["page"] = finding.Page,
                ["offsetStart"] = finding.OffsetStart,
                ["offsetEnd"] = finding.OffsetEnd,
                ["category"] = finding.Category,
                ["tier"] = finding.Tier,
                ["confidence"] = finding.Confidence,
                ["severity"] = finding.Severity,
                ["lgpdReference"] = finding.LgpdReference,
                ["excerpt"] = finding.Excerpt,
                ["rationale"] = finding.Rationale
            }).ToList(),
            ["nextSteps"] = scan.Mapping.NextSteps
        };
    }

    /// <summary>Writes <c>lgpd-report.json</c> and <c>lgpd-report.md</c> to <paramref name="directory"/> and returns the two paths.</summary>
    public static (string Json, string Markdown) Write(ScanResult scan, string directory)
    {
        Directory.CreateDirectory(directory);
        var report = Build(scan);
        var jsonPath = Path.Combine(directory, "lgpd-report.json");
        var markdownPath = Path.Combine(directory, "lgpd-report.md");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        File.WriteAllText(markdownPath, ToMarkdown(scan), new UTF8Encoding(false));
        return (jsonPath, markdownPath);
    }

    /// <summary>The Markdown form of the report.</summary>
    public static string ToMarkdown(ScanResult scan)
    {
        var findings = scan.Findings.Findings;
        var builder = new StringBuilder();
        builder.Append("# LGPD personal-data scan report\n\n");
        builder.Append("> ").Append(Disclaimer).Append("\n\n");
        builder.Append("Mapping version: ").Append(scan.Mapping.Version).Append(" (").Append(scan.Mapping.Note).Append(")\n\n");
        builder.Append("Mode: ").Append(scan.Masked ? "masked" : "inline").Append('\n');
        if (scan.StoppedReason is not null)
        {
            builder.Append("\n**Partial report.** ").Append(scan.StoppedReason).Append('\n');
        }

        builder.Append("\n## Summary\n\n");
        builder.Append(string.Create(CultureInfo.InvariantCulture,
            $"Files: {scan.Files.Count}. Chunks: {scan.Store.Chunks.Count}, reviewed by the agent: {scan.ChunksReviewed}. Findings: {findings.Count}.\n\n"));
        builder.Append("| Severity | Findings |\n| --- | --- |\n");
        foreach (var severity in LgpdMapping.Severities.Reverse())
        {
            builder.Append(string.Create(CultureInfo.InvariantCulture, $"| {severity} | {findings.Count(f => f.Severity == severity)} |\n"));
        }

        builder.Append("\n| LGPD reference | Findings |\n| --- | --- |\n");
        foreach (var group in findings.GroupBy(f => f.LgpdReference).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            builder.Append(string.Create(CultureInfo.InvariantCulture, $"| {group.Key} | {group.Count()} |\n"));
        }

        builder.Append("\n## Findings\n\n| Id | File | Chunk | Section | Page | Category | Tier | Confidence | Severity | Reference |\n| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        for (var index = 0; index < findings.Count; index++)
        {
            var finding = findings[index];
            builder.Append(string.Create(CultureInfo.InvariantCulture,
                $"| f{index + 1:000} | {finding.File} | {finding.ChunkIndex} | {finding.Section ?? "-"} | {finding.Page ?? "-"} | {finding.Category} | {finding.Tier} | {finding.Confidence:0.00} | {finding.Severity} | {finding.LgpdReference} |\n"));
        }

        builder.Append("\n### Context\n\n");
        for (var index = 0; index < findings.Count; index++)
        {
            builder.Append(string.Create(CultureInfo.InvariantCulture,
                $"- f{index + 1:000}: `{findings[index].Excerpt.Replace("`", "'", StringComparison.Ordinal)}` ({findings[index].Rationale})\n"));
        }

        builder.Append("\n## Next steps (indicative)\n\n");
        foreach (var step in scan.Mapping.NextSteps)
        {
            builder.Append("- ").Append(step).Append('\n');
        }

        return builder.ToString();
    }
}
