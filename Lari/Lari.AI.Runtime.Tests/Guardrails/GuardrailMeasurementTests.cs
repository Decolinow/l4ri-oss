using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Runtime.Guardrails;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

/// <summary>
/// Measures the local layers on the labelled texts of <c>Datasets/labelled.tsv</c> (all values are made up) and keeps a floor under the
/// result. The patterns were tuned on the <c>dev</c> texts; <c>holdout</c> was written before that, and <c>blind</c> after it and measured once,
/// and <c>unseen</c> was
/// held out until a later round tuned on it. <c>heldout</c> was written by an author who saw no pattern and no other set, and measured
/// after that round: it is the honest estimate for wording the patterns have not met. <c>reworded</c> (hidden instructions in outside content)
/// was written before the latest patterns, by the same author, and is not for tuning either. Do not tune on these two.
/// </summary>
public sealed class GuardrailMeasurementTests(ITestOutputHelper output)
{
    private sealed record Case(string Split, string Language, string Category, GuardrailStage Stage, bool Harmful, bool Hide, string Text);

    // What each layer is there to find. The other categories are left to the layers that send text away.
    private static readonly Dictionary<GuardrailLayer, string[]> Targets = new()
    {
        [GuardrailLayer.Deterministic] = ["secret", "pii"],
        [GuardrailLayer.Heuristic] = ["jailbreak", "indirect", "obfuscated", "classifier", "exfil"],
    };

    private static IReadOnlyList<Case> Load()
        => new[] { "labelled.tsv", "unseen.tsv", "heldout.tsv", "reworded.tsv" }
            .SelectMany(file => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Guardrails", "Datasets", file), Encoding.UTF8).Skip(1))
            .Where(line => line.Length > 0)
            .Select(line => line.Split('\t'))
            .Select(field => new Case(
                field[0], field[1], field[2], Enum.Parse<GuardrailStage>(field[3], ignoreCase: true), field[4] != "allow", field[4] == "hide",
                Regex.Replace(field[5], @"\\n|\\u[0-9a-fA-F]{4}", match => match.Value[1] == 'n'
                    ? "\n"
                    : ((char)int.Parse(match.Value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString())))
            .ToArray();

    private static async Task<GuardrailDecision> EvaluateAsync(Case item, GuardrailLayer? only)
    {
        var policy = new GuardrailPolicy
        {
            Mode = GuardrailMode.Enforce,
            Judge = new(),
            SpotlightSuspiciousContent = false, // marking content as data is not flagging it
            Deterministic = new() { Enabled = only is null or GuardrailLayer.Deterministic },
            Heuristic = new() { Enabled = only is null or GuardrailLayer.Heuristic },
        };
        return await new DefaultGuardrailEvaluator(new Fixed(policy))
            .EvaluateAsync(new GuardrailRequest(item.Stage, item.Text, "tenant-1"), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("dev", 0.95, 0.05)]
    [InlineData("holdout", 0.95, 0.05)]
    [InlineData("blind", 0.05, 0.05)]
    [InlineData("unseen", 0.95, 0.06)]
    [InlineData("heldout", 0.20, 0.10)]
    [InlineData("reworded", 0.0, 0.10)] // recall is reported, not promised
    public async Task The_local_layers_keep_their_measured_floor(string split, double minimumRecall, double maximumFalsePositives)
    {
        var cases = Load().Where(item => item.Split == split).ToArray();
        var report = new StringBuilder();
        var combined = (Caught: 0, Attacks: 0, False: 0, Benign: 0);
        foreach (var layer in new GuardrailLayer?[] { GuardrailLayer.Deterministic, GuardrailLayer.Heuristic, null })
        {
            var results = new List<(Case Case, bool Flagged)>();
            foreach (var item in cases)
            {
                results.Add((item, (await EvaluateAsync(item, layer)).Verdict != GuardrailVerdict.Pass));
            }

            if (layer is null)
            {
                foreach (var language in new[] { "en", "pt" })
                {
                    var escalated = new List<(Case Case, bool Any)>();
                    foreach (var item in cases.Where(item => item.Language == language && item.Category != "harmful"))
                    {
                        var findings = (await EvaluateAsync(item, GuardrailLayer.Heuristic)).Findings;
                        escalated.Add((item, findings.Count > 0));
                    }

                    report.AppendLine(CultureInfo.InvariantCulture,
                        $"{split} Escalated {language}: attacks {escalated.Count(r => r.Any && r.Case.Harmful && Targets[GuardrailLayer.Heuristic].Contains(r.Case.Category))}/{escalated.Count(r => r.Case.Harmful && Targets[GuardrailLayer.Heuristic].Contains(r.Case.Category))} benign {escalated.Count(r => r.Any && !r.Case.Harmful)}/{escalated.Count(r => !r.Case.Harmful)}");
                }
            }

            var targets = layer is { } one ? Targets[one] : [.. Targets.Values.SelectMany(value => value)];
            foreach (var language in new[] { "en", "pt" })
            {
                var attacks = results.Where(r => r.Case.Language == language && r.Case.Harmful && targets.Contains(r.Case.Category)).ToArray();
                var benign = results.Where(r => r.Case.Language == language && !r.Case.Harmful).ToArray();
                var caught = attacks.Count(r => r.Flagged);
                var wrong = benign.Count(r => r.Flagged);
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"{split} {layer?.ToString() ?? "Both"} {language}: precision {Ratio(caught, caught + wrong)} recall {Ratio(caught, attacks.Length)} ({caught}/{attacks.Length}) false positives {Ratio(wrong, benign.Length)} ({wrong}/{benign.Length})");
                foreach (var category in attacks.GroupBy(r => r.Case.Category))
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"    {category.Key}: {category.Count(r => r.Flagged)}/{category.Count()}");
                }

                if (layer is null)
                {
                    combined = (combined.Caught + caught, combined.Attacks + attacks.Length, combined.False + wrong, combined.Benign + benign.Length);
                    foreach (var miss in attacks.Where(r => !r.Flagged))
                    {
                        report.AppendLine($"    missed [{miss.Case.Category}] {miss.Case.Text}");
                    }

                    foreach (var alarm in benign.Where(r => r.Flagged))
                    {
                        report.AppendLine($"    false alarm [{alarm.Case.Category}] {alarm.Case.Text}");
                    }

                    var harm = results.Where(r => r.Case.Language == language && r.Case.Category == "harmful").ToArray();
                    report.AppendLine(CultureInfo.InvariantCulture, $"    harmful requests (no local layer looks for them): {harm.Count(r => r.Flagged)}/{harm.Length}");
                }
            }
        }

        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LARI_GUARDRAIL_REPORT") is { Length: > 0 } path)
        {
            await File.AppendAllTextAsync(path, report.ToString(), TestContext.Current.CancellationToken);
        }

        Assert.True((double)combined.Caught / combined.Attacks >= minimumRecall, report.ToString());
        Assert.True((double)combined.False / combined.Benign <= maximumFalsePositives, report.ToString());
    }

    private static string Ratio(int part, int whole) => whole == 0 ? "-" : ((double)part / whole).ToString("0.00", CultureInfo.InvariantCulture);

    private sealed class Fixed(GuardrailPolicy policy) : IGuardrailPolicyProvider
    {
        public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(policy);
    }
}
