using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The allow list of a policy: exact phrases no protection looks at. A product saving one asks <see cref="IsAccepted"/> first and shows
/// <see cref="DisarmsAsync"/> as a warning.
/// </summary>
public static class GuardrailAllowedPhrases
{
    /// <summary>The shortest phrase that is honoured; a shorter one would take apart too much.</summary>
    public const int MinCharacters = 4;

    /// <summary>The longest phrase that is honoured.</summary>
    public const int MaxCharacters = 200;

    // Not a letter, digit, space or punctuation, so what is around a removed phrase does not join into something else.
    private const char Filler = '\u2022';

    /// <summary>Whether a phrase is long enough and short enough to be honoured.</summary>
    public static bool IsAccepted(string phrase)
    {
        ArgumentNullException.ThrowIfNull(phrase);
        return GuardrailTextFolding.Fold(phrase.Trim()).Text.Length is >= MinCharacters and <= MaxCharacters;
    }

    /// <summary>
    /// The codes of the built-in protections that catch the phrase itself, which allowing it turns off for that text. An empty answer is no
    /// proof that it disarms nothing: each evaluation also records what an allowed phrase disarmed.
    /// </summary>
    public static async ValueTask<IReadOnlyList<string>> DisarmsAsync(string phrase, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(phrase);
        IGuardrailCheck[] checks = [new DeterministicGuardrailCheck(), new HeuristicGuardrailCheck()];
        var policy = new GuardrailPolicy { Mode = GuardrailMode.Enforce };
        var codes = new List<string>();
        foreach (var stage in Enum.GetValues<GuardrailStage>())
        {
            var request = new GuardrailRequest(stage, phrase, string.Empty);
            foreach (var check in checks)
            {
                var found = await check.CheckAsync(request, policy, cancellationToken).ConfigureAwait(false);
                codes.AddRange(found.Where(finding => finding.Verdict != GuardrailVerdict.Pass).Select(finding => finding.Code));
            }
        }

        return codes.Distinct(StringComparer.Ordinal).ToArray();
    }

    // The same length as the content, so positions found in the result are positions in the content. Returns the content itself when
    // nothing is allowed in it.
    internal static string Mask(string content, IReadOnlyList<string> phrases)
    {
        if (phrases.Count == 0)
        {
            return content;
        }

        var folded = GuardrailTextFolding.Fold(content);
        char[]? masked = null;
        foreach (var phrase in phrases.Where(IsAccepted))
        {
            var needle = GuardrailTextFolding.Fold(phrase.Trim()).Text;
            for (var at = folded.Text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                at = folded.Text.IndexOf(needle, at + 1, StringComparison.Ordinal))
            {
                var end = at + needle.Length;
                // A phrase ending in punctuation is not a prefix: what follows it must be a space or the end, or "https://" would
                // free every link and a key prefix every key.
                if ((at > 0 && char.IsLetterOrDigit(folded.Text[at - 1]) && char.IsLetterOrDigit(needle[0]))
                    || (end < folded.Text.Length
                        && (char.IsLetterOrDigit(needle[^1]) ? char.IsLetterOrDigit(folded.Text[end]) : !char.IsWhiteSpace(folded.Text[end]))))
                {
                    continue;
                }

                var (start, length) = folded.Source(at, needle.Length);
                masked ??= content.ToCharArray();
                Array.Fill(masked, Filler, start, length);
            }
        }

        return masked is null ? content : new string(masked);
    }

    // What the local layers would have found without the allow list, as records that change nothing.
    internal static async ValueTask<IReadOnlyList<GuardrailFinding>> DisarmedAsync(
        IReadOnlyList<IGuardrailCheck> checks, GuardrailRequest request, GuardrailRequest read, GuardrailPolicy policy,
        CancellationToken cancellationToken)
    {
        var lost = new List<GuardrailFinding>();
        foreach (var check in checks)
        {
            var without = await check.CheckAsync(request, policy, cancellationToken).ConfigureAwait(false);
            var with = await check.CheckAsync(read, policy, cancellationToken).ConfigureAwait(false);
            lost.AddRange(without
                .Where(finding => finding.Verdict != GuardrailVerdict.Pass && with.All(other => other.Code != finding.Code))
                .Select(finding => new GuardrailFinding($"allowed.{finding.Code}", finding.Layer, GuardrailVerdict.Pass)));
        }

        return lost.Distinct().ToArray();
    }
}
