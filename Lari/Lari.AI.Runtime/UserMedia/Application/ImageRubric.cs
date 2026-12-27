using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.UserMedia.Ports;

namespace Lari.AI.Runtime.UserMedia.Application;

/// <summary>
/// A named, simple rubric for judging images: a list of criteria that the vision model scores from 0 to 1 with a reason each.
/// It turns the criteria into the JSON schema the answer must match and checks that every criterion is answered exactly once.
/// </summary>
public static partial class ImageRubric
{
    /// <summary>Most criteria of one rubric.</summary>
    public const int MaxCriteria = 12;

    /// <summary>Longest description of one criterion.</summary>
    public const int MaxDescriptionCharacters = 300;

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^\s*([a-z][a-z0-9_]{0,39})\s*[:=]\s*(\S.*)$", RegexOptions.Singleline)]
    private static partial Regex NamedPattern();

    /// <summary>
    /// Reads criteria written as <c>id: what is judged</c> (or just the description, which gets the id <c>c1</c>, <c>c2</c>, ...).
    /// Returns <c>null</c> and sets <paramref name="error"/> when an entry is empty or too long, or there are too many or duplicates.
    /// </summary>
    public static IReadOnlyList<ImageRubricCriterion>? Parse(IReadOnlyList<string> entries, out string? error)
    {
        error = null;
        if (entries.Count is 0 or > MaxCriteria)
        {
            error = $"A rubric has 1 to {MaxCriteria} criteria.";
            return null;
        }

        var criteria = new List<ImageRubricCriterion>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index]?.Trim() ?? string.Empty;
            var named = NamedPattern().Match(entry);
            var id = named.Success ? named.Groups[1].Value : $"c{index + 1}";
            var description = Clean(named.Success ? named.Groups[2].Value : entry);
            if (description.Length is 0 or > MaxDescriptionCharacters)
            {
                error = $"Each criterion needs a description of 1 to {MaxDescriptionCharacters} characters.";
                return null;
            }

            criteria.Add(new ImageRubricCriterion(id, description));
        }

        if (!TryValidate(criteria, out error))
        {
            return null;
        }

        return criteria;
    }

    /// <summary>Checks the ids and descriptions of a rubric.</summary>
    public static bool TryValidate(IReadOnlyList<ImageRubricCriterion> criteria, out string? error)
    {
        error = null;
        if (criteria.Count is 0 or > MaxCriteria)
        {
            error = $"A rubric has 1 to {MaxCriteria} criteria.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var criterion in criteria)
        {
            if (criterion is null || !IdPattern().IsMatch(criterion.Id ?? string.Empty))
            {
                error = "A criterion id is lower case letters, digits and underscores, starting with a letter.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(criterion.Description) || criterion.Description.Length > MaxDescriptionCharacters)
            {
                error = $"Each criterion needs a description of 1 to {MaxDescriptionCharacters} characters.";
                return false;
            }

            if (!seen.Add(criterion.Id!))
            {
                error = $"The criterion id '{criterion.Id}' is used twice.";
                return false;
            }
        }

        return true;
    }

    /// <summary>The JSON schema (as text) an answer to <paramref name="criteria"/> must match.</summary>
    public static string BuildSchema(IReadOnlyList<ImageRubricCriterion> criteria)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["required"] = new[] { "criteria" },
            ["properties"] = new Dictionary<string, object?>
            {
                ["criteria"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["minItems"] = criteria.Count,
                    ["maxItems"] = criteria.Count,
                    ["items"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["required"] = new[] { "id", "score", "reason" },
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["id"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = criteria.Select(c => c.Id).ToArray() },
                            ["score"] = new Dictionary<string, object?> { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                            ["reason"] = new Dictionary<string, object?> { ["type"] = "string", ["maxLength"] = 400 }
                        }
                    }
                },
                ["summary"] = new Dictionary<string, object?> { ["type"] = "string", ["maxLength"] = 600 }
            }
        });

    /// <summary>The instruction that lists the criteria for the model.</summary>
    public static string Describe(IReadOnlyList<ImageRubricCriterion> criteria)
        => "Score the images against each criterion from 0 (not met) to 1 (fully met) with a one-sentence reason. "
            + "Answer every criterion exactly once, using its id:\n"
            + string.Join("\n", criteria.Select(c => $"- {c.Id}: {c.Description}"));

    /// <summary>Checks that every criterion is answered exactly once and none is invented; <c>null</c> when it is.</summary>
    public static string? CheckAnswer(IReadOnlyList<ImageRubricCriterion> criteria, JsonElement answer)
    {
        if (!answer.TryGetProperty("criteria", out var scored) || scored.ValueKind != JsonValueKind.Array)
        {
            return "$.criteria: missing";
        }

        var expected = criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in scored.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            if (id is null || !expected.Contains(id))
            {
                return $"$.criteria: unknown criterion '{id}'";
            }

            if (!answered.Add(id))
            {
                return $"$.criteria: criterion '{id}' answered twice";
            }
        }

        return answered.Count == expected.Count ? null : "$.criteria: a criterion is missing";
    }

    /// <summary>The mean score of an answer that passed <see cref="CheckAnswer"/>, rounded to four decimals.</summary>
    public static double Overall(JsonElement answer)
        => Math.Round(answer.GetProperty("criteria").EnumerateArray().Average(item => item.GetProperty("score").GetDouble()), 4);

    private static string Clean(string text)
        => string.Join(' ', new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
