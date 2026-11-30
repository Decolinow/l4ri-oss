using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.LgpdScan;

/// <summary>
/// What the scripted model does for each chunk, as one reactive rule: call <c>detect_personal_data</c>, judge every candidate from
/// its category, tier and masked excerpt, report the ones it confirms in one turn and answer with a one-line summary. It ignores the
/// decoys of the fixture (a sentence that explains a format, a mailbox in a code comment, a health word in an awareness notice).
/// That makes the offline evaluation 1.00 by construction: it proves the plumbing and the detector, not the quality of a model.
/// </summary>
public sealed class AuditorPolicy
{
    private static readonly Regex ChunkId = new(@"chunk (?<id>c\d{4,})", RegexOptions.CultureInvariant);
    private static readonly Regex FormatExplanation = new(@"\b(written as|format|looks like|pattern)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex PersonMarker = new(
        @"\b(employee|patient|reported|diagnosed|attends|follow-up|appointment|takes|prescribed)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly LgpdMapping _mapping;

    /// <summary>Creates the rule over the mapping the report uses.</summary>
    public AuditorPolicy(LgpdMapping mapping) => _mapping = mapping;

    /// <summary>The rule for <see cref="ScriptedChatClient.WhenRequest"/>.</summary>
    public ScriptStep? Decide(ScriptedRequest request)
    {
        var chunkId = ChunkId.Match(request.LastUserText) is { Success: true } match ? match.Groups["id"].Value : null;
        if (chunkId is null)
        {
            return null;
        }

        var calls = CallsOfCurrentTurn(request);
        if (calls.Count == 0)
        {
            return ScriptStep.ToolCall("detect_personal_data", new Dictionary<string, object?> { ["chunkId"] = chunkId });
        }

        if (calls.Any(call => call.Name == "report_finding"))
        {
            return ScriptStep.Text($"Reviewed chunk {chunkId}: {calls.Count(call => call.Name == "report_finding")} candidates reported.");
        }

        using var detected = JsonDocument.Parse(calls[0].Result);
        var reports = new List<(string Name, IDictionary<string, object?> Arguments)>();
        var ignored = 0;
        foreach (var candidate in detected.RootElement.GetProperty("candidates").EnumerateArray())
        {
            var category = candidate.GetProperty("category").GetString() ?? string.Empty;
            var tier = candidate.GetProperty("tier").GetString() ?? string.Empty;
            var excerpt = candidate.GetProperty("maskedExcerpt").GetString() ?? string.Empty;
            if (!Confirms(category, excerpt))
            {
                ignored++;
                continue;
            }

            var entry = _mapping.Classes[category];
            reports.Add(("report_finding", new Dictionary<string, object?>
            {
                ["chunkId"] = chunkId,
                ["candidateId"] = candidate.GetProperty("candidateId").GetString(),
                ["category"] = category,
                ["confidence"] = LgpdTools.ConfidenceOf(tier),
                ["severity"] = entry.Severity,
                ["lgpdReference"] = entry.Reference,
                ["rationale"] = Rationale(category, tier)
            }));
        }

        return reports.Count == 0
            ? ScriptStep.Text($"Reviewed chunk {chunkId}: no candidate confirmed ({ignored} ignored).")
            : ScriptStep.ToolCalls(reports.Select(report => (report.Name, (IDictionary<string, object?>?)report.Arguments)).ToArray());
    }

    private static bool Confirms(string category, string excerpt) => category switch
    {
        "cpf" or "cnpj" => !FormatExplanation.IsMatch(excerpt),
        "email" => !excerpt.Contains("//", StringComparison.Ordinal),
        "health" => PersonMarker.IsMatch(excerpt),
        _ => true
    };

    private static string Rationale(string category, string tier) => category switch
    {
        "cpf" => tier == PersonalDataDetector.Validated
            ? "Individual taxpayer number with correct check digits next to personal context."
            : "Individual taxpayer number in the usual format, with check digits that do not verify; treat it as a likely identifier.",
        "cnpj" => "Company taxpayer number in the usual format of a business contact.",
        "rg" => "Identity document number labelled as an RG.",
        "email" => "E-mail address of a contact.",
        "phone" => "Brazilian telephone number of a contact.",
        "address" => "Street address or postal code of a person or a business.",
        "health" => "Health information about a person, in a sentence that describes that person.",
        _ => "Credential in a shape that grants access if it is real; rotate it if it is."
    };

    private sealed record Call(string Name, string Result);

    private static List<Call> CallsOfCurrentTurn(ScriptedRequest request)
    {
        var lastUser = request.Messages.ToList().FindLastIndex(message => message.Role == ChatRole.User);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var calls = new List<Call>();
        foreach (var message in request.Messages.Skip(Math.Max(lastUser, 0) + 1))
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        break;
                    case FunctionResultContent result:
                        calls.Add(new Call(
                            names.GetValueOrDefault(result.CallId, string.Empty),
                            result.Result switch
                            {
                                null => string.Empty,
                                string text => text,
                                JsonElement element => element.ToString(),
                                var other => JsonSerializer.Serialize(other)
                            }));
                        break;
                }
            }
        }

        return calls;
    }
}
