using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The rules of a policy (<see cref="GuardrailPolicy.Rules"/>), part of the deterministic layer. A finding is reported as
/// <c>custom.&lt;id&gt;</c>. A rule that only logs or warns passes and carries no span, so it hides nothing from the later layers.
/// The evaluator runs this check also when a host replaces the built-in ones.
/// </summary>
public sealed class CustomRuleGuardrailCheck : IGuardrailCheck
{
    private const int MaxCachedExpressions = 2_000;
    private const string TimeoutCode = "custom.timeout";
    private const string InvalidCode = "custom.invalid";

    private static readonly ConcurrentDictionary<string, Regex?> Expressions = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public GuardrailLayer Layer => GuardrailLayer.Deterministic;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GuardrailFinding>> CheckAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        var findings = new List<GuardrailFinding>();
        var rules = policy.Rules.Where(rule => Applies(rule, request)).ToArray();
        if (rules.Length == 0 || request.Content.Length > policy.MaxContentCharacters)
        {
            return ValueTask.FromResult<IReadOnlyList<GuardrailFinding>>(findings);
        }

        var plain = GuardrailTextFolding.Fold(request.Content);
        var disguised = GuardrailObfuscationFolding.Fold(plain);
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = $"custom.{rule.Id}";
            string? failed = null;
            var spans = rule.Kind == GuardrailRuleKind.Pattern
                ? Expression(rule.Pattern, plain, out failed)
                : Text(rule.Pattern, plain, disguised, rule.Kind == GuardrailRuleKind.Word);

            if (spans.Count > 0 && rule.Exceptions.Count > 0)
            {
                var excepted = rule.Exceptions.SelectMany(phrase => Text(phrase, plain, disguised, wholeWords: true)).ToArray();
                spans.RemoveAll(span => excepted.Any(around =>
                    around.Start <= span.Start && around.Start + around.Length >= span.Start + span.Length));
            }

            if (spans.Count > 0)
            {
                var verdict = Verdict(rule.Action);
                if (verdict == GuardrailVerdict.Pass)
                {
                    findings.Add(new GuardrailFinding(code, Layer, verdict) { Warns = rule.Action == GuardrailRuleAction.Warn });
                }
                else
                {
                    findings.AddRange(spans.Distinct().Select(span => new GuardrailFinding(
                        code, Layer, verdict, Span: new GuardrailSpan(span.Start, span.Length, $"[redacted:{code}]"))));
                }
            }

            // An expression that could not be read counts as a failure of the layer.
            if (failed is not null)
            {
                findings.Add(new GuardrailFinding(failed, Layer, policy.Deterministic.OnFailure switch
                {
                    GuardrailFailureMode.FailOpen => GuardrailVerdict.Pass,
                    GuardrailFailureMode.FailToReview => GuardrailVerdict.Review,
                    _ => GuardrailVerdict.Block,
                }));
            }
        }

        return ValueTask.FromResult<IReadOnlyList<GuardrailFinding>>(findings);
    }

    private static bool Applies(GuardrailRule rule, GuardrailRequest request)
        => rule.Enabled
            && rule.Stages.Contains(request.Stage)
            && (rule.Agents.Count == 0 || rule.Agents.Contains(request.AgentId, StringComparer.Ordinal))
            && (rule.Channels.Count == 0 || rule.Channels.Contains(request.Channel, StringComparer.OrdinalIgnoreCase));

    private static GuardrailVerdict Verdict(GuardrailRuleAction action) => action switch
    {
        GuardrailRuleAction.Log or GuardrailRuleAction.Warn => GuardrailVerdict.Pass,
        GuardrailRuleAction.Redact => GuardrailVerdict.Redact,
        GuardrailRuleAction.Hold or GuardrailRuleAction.RequireApproval => GuardrailVerdict.Review,
        _ => GuardrailVerdict.Block,
    };

    // Looked for with and without the disguises undone: undoing them can also break a match, as with a symbol right after a word.
    private static List<(int Start, int Length)> Text(
        string pattern, GuardrailTextFolding plain, GuardrailObfuscationFolding disguised, bool wholeWords)
    {
        var spans = new List<(int Start, int Length)>();
        var folded = GuardrailTextFolding.Fold(pattern.Trim());
        Find(plain.Text, folded.Text, plain.Source);
        Find(disguised.Text, GuardrailObfuscationFolding.Fold(folded).Text, disguised.Source);
        return spans;

        void Find(string text, string needle, Func<int, int, (int Start, int Length)> source)
        {
            if (needle.Length == 0)
            {
                return;
            }

            for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
            {
                var end = at + needle.Length;
                if (wholeWords
                    && ((at > 0 && char.IsLetterOrDigit(text[at - 1]) && char.IsLetterOrDigit(needle[0]))
                        || (end < text.Length && char.IsLetterOrDigit(text[end]) && char.IsLetterOrDigit(needle[^1]))))
                {
                    continue;
                }

                spans.Add(source(at, needle.Length));
            }
        }
    }

    private static List<(int Start, int Length)> Expression(string pattern, GuardrailTextFolding plain, out string? failed)
    {
        failed = null;
        var spans = new List<(int Start, int Length)>();
        if (Expressions.Count >= MaxCachedExpressions)
        {
            Expressions.Clear();
        }

        var regex = Expressions.GetOrAdd(pattern, static text =>
        {
            try
            {
                return GuardrailPatternValidator.Compile(text);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return null;
            }
        });
        if (regex is null)
        {
            failed = InvalidCode;
            return spans;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            foreach (var match in regex.EnumerateMatches(plain.Text))
            {
                if (match.Length > 0)
                {
                    spans.Add(plain.Source(match.Index, match.Length));
                }

                if (Stopwatch.GetElapsedTime(started) > GuardrailPatternValidator.MatchTimeout)
                {
                    failed = TimeoutCode;
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            failed = TimeoutCode;
        }

        return spans;
    }
}
