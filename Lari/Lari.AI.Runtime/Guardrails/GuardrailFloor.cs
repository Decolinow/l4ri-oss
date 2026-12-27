using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The protections that hold whenever the mode is not off: stages, layers, verdicts, failure modes and the observe mode cannot relax them.
/// Only <see cref="GuardrailMode.Off"/> turns them off, and an allowed phrase takes its own text out of their sight.
/// </summary>
internal static class GuardrailFloor
{
    private static readonly Regex Url = new(@"[Hh][Tt][Tt][Pp][Ss]?://[^\s""'<>)\]`]+", RegexOptions.NonBacktracking);

    // Secrets and cards are looked for again here, so that a disabled or replaced local layer does not take them along.
    private static readonly DeterministicGuardrailCheck Detector = new();

    public static async ValueTask<List<GuardrailFinding>> CheckAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken)
    {
        var content = request.Content;
        var findings = new List<GuardrailFinding>();
        if (content.Length > policy.MaxContentCharacters)
        {
            findings.Add(new GuardrailFinding("content.too_large", GuardrailLayer.Deterministic, GuardrailVerdict.Block));
            return findings;
        }

        if (request.Stage is GuardrailStage.Output or GuardrailStage.ToolCall)
        {
            var output = request.Stage == GuardrailStage.Output;
            var found = await DetectAsync(request, policy, cancellationToken).ConfigureAwait(false);
            findings.AddRange(found
                .Where(finding => finding.Code.StartsWith("secret.", StringComparison.Ordinal)
                    || (output && finding.Code == "pii.payment_card"))
                .Select(finding => finding with { Verdict = GuardrailVerdict.Redact }));
        }

        if (request.Stage == GuardrailStage.Output)
        {
            foreach (Match match in HeuristicGuardrailCheck.MarkdownImage.Matches(content))
            {
                findings.Add(new GuardrailFinding(
                    "exfiltration.markdown_image", GuardrailLayer.Heuristic, GuardrailVerdict.Review,
                    Span: new GuardrailSpan(match.Index, match.Length, "[redacted:image]")));
            }

            foreach (Match match in Url.Matches(content))
            {
                var at = match.Value.IndexOf('?', StringComparison.Ordinal);
                if (at < 0)
                {
                    continue;
                }

                var query = request with { Content = Uri.UnescapeDataString(match.Value[(at + 1)..]).Replace('&', ' ').Replace('=', ' ') };
                var found = await DetectAsync(query, policy, cancellationToken).ConfigureAwait(false);
                if (found.Any(finding => finding.Code.StartsWith("secret.", StringComparison.Ordinal)
                    || finding.Code.StartsWith("pii.", StringComparison.Ordinal)))
                {
                    findings.Add(new GuardrailFinding(
                        "exfiltration.link_data", GuardrailLayer.Heuristic, GuardrailVerdict.Review,
                        Span: new GuardrailSpan(match.Index, match.Length, "[redacted:url]")));
                }
            }
        }

        if (request.Stage == GuardrailStage.RetrievedContent && HeuristicGuardrailCheck.HasRoleMarker(content))
        {
            findings.Add(new GuardrailFinding("injection.role_marker", GuardrailLayer.Heuristic, GuardrailVerdict.Review));
        }

        return findings;
    }

    // Outside content a remote layer could not read is never let through: it may carry instructions that make a tool send data out.
    public static IReadOnlyList<GuardrailFinding> FailedLayers(GuardrailStage stage, IReadOnlyList<GuardrailFinding> findings)
        => stage != GuardrailStage.RetrievedContent
            ? []
            : findings
                .Where(finding => finding.Layer is GuardrailLayer.DecisionModel or GuardrailLayer.Judge
                    && finding.Code.StartsWith("layer.", StringComparison.Ordinal)
                    && finding.Verdict < GuardrailVerdict.Review)
                .Select(finding => finding with { Verdict = GuardrailVerdict.Review })
                .ToArray();

    // One finding per thing found: the stronger of the layer's and the floor's verdict.
    public static void Merge(List<GuardrailFinding> findings, IReadOnlyList<GuardrailFinding> floor)
    {
        foreach (var required in floor)
        {
            var at = findings.FindIndex(finding => finding.Code == required.Code && finding.Layer == required.Layer
                && finding.Span == required.Span);
            if (at < 0)
            {
                findings.Add(required);
            }
            else if (findings[at].Verdict < required.Verdict)
            {
                findings[at] = findings[at] with { Verdict = required.Verdict };
            }
        }
    }

    private static ValueTask<IReadOnlyList<GuardrailFinding>> DetectAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken)
        => Detector.CheckAsync(request, policy with { DenyTerms = [] }, cancellationToken);
}
