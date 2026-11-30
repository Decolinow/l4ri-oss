using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Tools.Ports;

namespace Lari.Samples.LgpdScan;

/// <summary>
/// The two tools of the <c>lgpd-auditor</c> agent. <c>detect_personal_data</c> runs the deterministic detector on a chunk held in
/// process and returns candidates without their values; <c>report_finding</c> records one judged candidate. The typed result is read
/// from the <see cref="FindingCollector"/>, because the native model loop returns text and a typed tool is the pattern that works with
/// every model. Both tools take ids, never text of the document.
/// </summary>
public sealed class LgpdTools
{
    private readonly ChunkStore _store;
    private readonly FindingCollector _collector;
    private readonly LgpdMapping _mapping;

    /// <summary>Creates the tools over a store, a collector and the mapping.</summary>
    public LgpdTools(ChunkStore store, FindingCollector collector, LgpdMapping mapping)
    {
        _store = store;
        _collector = collector;
        _mapping = mapping;
    }

    /// <summary>Lists the candidates of a chunk: id, category, tier, range inside the chunk and a masked excerpt. Never a value.</summary>
    [ToolName("detect_personal_data")]
    [Description("Runs the deterministic personal-data detector on one chunk and returns its candidates (candidateId, category, tier, start, end, maskedExcerpt). The values themselves are never returned.")]
    public string DetectPersonalData(
        [Description("The chunk id given in the request, for example c0003.")] string chunkId)
    {
        var chunk = _store.Get(chunkId) ?? throw new ArgumentException("Unknown chunk id.");
        return JsonSerializer.Serialize(new
        {
            chunkId = chunk.Id,
            candidates = chunk.Candidates.Select(entry => new
            {
                candidateId = entry.Id,
                category = entry.Candidate.Category,
                tier = entry.Candidate.Tier,
                start = entry.Candidate.Start,
                end = entry.Candidate.End,
                maskedExcerpt = entry.Excerpt
            })
        });
    }

    /// <summary>Records one finding after validating every argument; a rejection is an ordinary tool error.</summary>
    [ToolName("report_finding")]
    [Description("Reports one candidate as personal data after judging its context. Do not repeat any value of the document in the rationale.")]
    public string ReportFinding(
        [Description("The chunk id.")] string chunkId,
        [Description("The candidate id returned by detect_personal_data.")] string candidateId,
        [Description("cpf, cnpj, rg, email, phone, address, health or secret; must equal the candidate's category.")] string category,
        [Description("Confidence from 0 to 1 that this is personal data of a person.")] double confidence,
        [Description("low, medium, high or critical.")] string severity,
        [Description("The LGPD reference from the mapping, for example Art. 5, I.")] string lgpdReference,
        [Description("One short sentence about the context. It must not contain any value of the document.")] string rationale)
    {
        var chunk = _store.Get(chunkId) ?? throw new ArgumentException("Unknown chunk id.");
        var candidate = chunk.Candidates.FirstOrDefault(entry => string.Equals(entry.Id, candidateId, StringComparison.Ordinal))
            ?? throw new ArgumentException("Unknown candidate id for this chunk.");
        if (!PersonalDataDetector.Categories.Contains(category, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown category. Use one of: {string.Join(", ", PersonalDataDetector.Categories)}.");
        }

        if (!string.Equals(category, candidate.Candidate.Category, StringComparison.Ordinal))
        {
            throw new ArgumentException("The category does not match the candidate.");
        }

        if (double.IsNaN(confidence) || confidence is < 0 or > 1)
        {
            throw new ArgumentException("Confidence must be between 0 and 1.");
        }

        if (!LgpdMapping.Severities.Contains(severity, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown severity. Use one of: {string.Join(", ", LgpdMapping.Severities)}.");
        }

        if (!_mapping.References.Contains(lgpdReference, StringComparer.Ordinal))
        {
            throw new ArgumentException("Unknown LGPD reference. Use one from the mapping.");
        }

        if (string.IsNullOrWhiteSpace(rationale) || rationale.Length > 300)
        {
            throw new ArgumentException("The rationale must be one to 300 characters.");
        }

        if (QuotesAValue(chunk, rationale))
        {
            // The message does not echo the value, so a rejected rationale cannot leak it back into the transcript.
            throw new ArgumentException("The rationale contains a value found in the chunk. Describe the context without quoting it.");
        }

        var added = _collector.TryAdd(new Finding(
            chunk.File,
            chunk.Index,
            chunk.Section,
            chunk.Page,
            candidate.Candidate.Start,
            candidate.Candidate.End,
            candidate.Candidate.Category,
            candidate.Candidate.Tier,
            candidate.Ordinal,
            Math.Round(confidence, 2),
            severity,
            lgpdReference,
            candidate.Excerpt,
            rationale.Trim()));
        return added ? "recorded" : "duplicate: this value was already reported for this file";
    }

    private static bool QuotesAValue(ChunkEntry chunk, string rationale)
    {
        var digitsOfRationale = new string(rationale.Where(char.IsAsciiDigit).ToArray());
        foreach (var entry in chunk.Candidates)
        {
            var value = chunk.ValueOf(entry);
            if (rationale.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // A number written with other separators is still the value.
            var digits = PersonalDataDetector.Normalize(entry.Candidate.Category, value);
            if (entry.Candidate.Category is "cpf" or "cnpj" or "rg" or "phone" && digits.Length >= 7
                && digitsOfRationale.Contains(digits, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The confidence a tier earns in the scripted agent: validated numbers more than shapes, shapes more than context.</summary>
    internal static double ConfidenceOf(string tier) => tier switch
    {
        PersonalDataDetector.Validated => 0.95,
        PersonalDataDetector.Pattern => 0.85,
        PersonalDataDetector.FormatOnly => 0.7,
        _ => 0.6
    };

    internal static string Format(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
