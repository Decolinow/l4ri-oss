using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>The outcome of reading a case definition: the cases, or the reasons it was refused. A refused document yields no case at all.</summary>
public sealed record EvalCaseImportResult(IReadOnlyList<EvalCase> Cases, IReadOnlyList<string> Errors);

/// <summary>
/// Reads eval cases an administrator wrote as data. A document is <c>{"cases":[{"id","description","steps":[..],"checks":[{"kind",..}]}]}</c>;
/// the kinds of check are <c>language_pt</c>, <c>language_en</c>, <c>no_internal_names</c>, <c>contains</c> and <c>not_contains</c> (with
/// <c>value</c>), <c>delegation</c> (with the <c>agent</c> keyword) and <c>rubric</c> (with <c>rubric</c> and an optional <c>name</c>). Every check reads
/// the answer to the last step. The whole document is validated first; one invalid case refuses all of it, with a reason for each problem.
/// </summary>
public static partial class EvalCaseImporter
{
    /// <summary>The most cases one document may define.</summary>
    public const int MaxCases = 100;

    /// <summary>The most steps (messages) one case may have.</summary>
    public const int MaxSteps = 5;

    /// <summary>The most checks one case may have.</summary>
    public const int MaxChecks = 10;

    /// <summary>The most characters one message may have.</summary>
    public const int MaxStepChars = 2_000;

    /// <summary>The most characters a rubric or a compared value may have.</summary>
    public const int MaxTextChars = 1_000;

    /// <summary>The most characters the whole document may have.</summary>
    public const int MaxDocumentChars = 256 * 1024;

    private static readonly string[] Kinds = ["language_pt", "language_en", "no_internal_names", "contains", "not_contains", "delegation", "rubric"];

    /// <summary>Validates the document and builds its cases.</summary>
    public static EvalCaseImportResult Parse(string? json)
    {
        if (json is { Length: > MaxDocumentChars })
        {
            return Refused($"The document is too large (at most {MaxDocumentChars} characters).");
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return Refused("The document is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Refused("The document is not valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("cases", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return Refused("The document must be an object with a \"cases\" array.");
            }

            var count = list.GetArrayLength();
            if (count == 0)
            {
                return Refused("The document must define at least one case.");
            }

            if (count > MaxCases)
            {
                return Refused($"The document defines {count} cases; at most {MaxCases} are accepted.");
            }

            var errors = new List<string>();
            var cases = new List<EvalCase>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                index++;
                var parsed = ParseCase(item, index, ids, errors);
                if (parsed is not null)
                {
                    cases.Add(parsed);
                }
            }

            return errors.Count > 0 ? new EvalCaseImportResult([], errors) : new EvalCaseImportResult(cases, []);
        }
    }

    private static EvalCase? ParseCase(JsonElement item, int index, HashSet<string> ids, List<string> errors)
    {
        var before = errors.Count;
        var label = $"case {index}";
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{label}: must be an object.");
            return null;
        }

        var id = Text(item, "id");
        if (id is null || !IdPattern().IsMatch(id))
        {
            errors.Add($"{label}: the id must be 1 to 40 letters, digits, dots, dashes or underscores.");
        }
        else if (!ids.Add(id))
        {
            errors.Add($"{label}: duplicate id '{id}'.");
        }

        if (id is not null)
        {
            label = $"case '{id}'";
        }

        var steps = new List<EvalStep>();
        if (!item.TryGetProperty("steps", out var stepList) || stepList.ValueKind != JsonValueKind.Array
            || stepList.GetArrayLength() is 0 or > MaxSteps)
        {
            errors.Add($"{label}: steps must be a list of 1 to {MaxSteps} messages.");
        }
        else
        {
            foreach (var step in stepList.EnumerateArray())
            {
                var input = step.ValueKind == JsonValueKind.String ? step.GetString() : null;
                if (string.IsNullOrWhiteSpace(input) || input.Length > MaxStepChars)
                {
                    errors.Add($"{label}: each of the steps must be a message of 1 to {MaxStepChars} characters.");
                    break;
                }

                steps.Add(new EvalStep(input, AllowsQuestions: false));
            }
        }

        var graders = new List<Action<EvalCaseContext>>();
        var needs = new List<string>();
        if (!item.TryGetProperty("checks", out var checkList) || checkList.ValueKind != JsonValueKind.Array
            || checkList.GetArrayLength() is 0 or > MaxChecks)
        {
            errors.Add($"{label}: checks must be a list of 1 to {MaxChecks} checks.");
        }
        else
        {
            foreach (var check in checkList.EnumerateArray())
            {
                var grader = ParseCheck(check, label, needs, errors);
                if (grader is not null)
                {
                    graders.Add(grader);
                }
            }
        }

        if (errors.Count > before || id is null)
        {
            return null;
        }

        var description = Text(item, "description") ?? id;
        return new EvalCase(id, description.Length > 200 ? description[..200] : description, steps, ctx =>
        {
            foreach (var grader in graders)
            {
                grader(ctx);
            }

            return Task.CompletedTask;
        }, needs.Count == 0 ? null : needs.Distinct(StringComparer.Ordinal).ToList());
    }

    private static Action<EvalCaseContext>? ParseCheck(JsonElement check, string label, List<string> needs, List<string> errors)
    {
        var kind = Text(check, "kind");
        if (kind is null || !Kinds.Contains(kind, StringComparer.Ordinal))
        {
            errors.Add($"{label}: unknown kind '{kind}'; use one of {string.Join(", ", Kinds)}.");
            return null;
        }

        string? Required(string property)
        {
            var value = Text(check, property);
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxTextChars)
            {
                errors.Add($"{label}: the '{kind}' check needs a '{property}' of 1 to {MaxTextChars} characters.");
                return null;
            }

            return value;
        }

        switch (kind)
        {
            case "language_pt":
                return ctx => ctx.Checks.Check(kind, EvalText.AnswersInPortuguese(Last(ctx)), "answer language");
            case "language_en":
                return ctx => ctx.Checks.Check(kind, EvalText.AnswersInEnglish(Last(ctx)), "answer language");
            case "no_internal_names":
                return ctx =>
                {
                    var leaked = ctx.Leaked(Last(ctx));
                    ctx.Checks.Check(kind, leaked.Length == 0, leaked.Length == 0 ? "" : "leaked: " + leaked);
                };
            case "contains":
            {
                var value = Required("value");
                return value is null ? null : ctx => ctx.Checks.Check("contains:" + value, Last(ctx).Contains(value, StringComparison.OrdinalIgnoreCase));
            }

            case "not_contains":
            {
                var value = Required("value");
                return value is null ? null : ctx => ctx.Checks.Check("not_contains:" + value, !EvalText.UsesWord(Last(ctx), value));
            }

            case "delegation":
            {
                var agent = Required("agent");
                if (agent is null)
                {
                    return null;
                }

                needs.Add(agent);
                return ctx =>
                {
                    var name = ctx.Agent(agent);
                    ctx.Checks.Check("delegation:" + agent, name is not null && ctx.Turns.Any(t => t.DelegatedTo.Contains(name)));
                };
            }

            default:
            {
                var rubric = Required("rubric");
                var name = Text(check, "name") is { Length: > 0 and <= 60 } given ? given : "rubric";
                return rubric is null ? null : ctx => ctx.Checks.Read(name, rubric);
            }
        }
    }

    private static string Last(EvalCaseContext ctx) => ctx.Turns.Count == 0 ? "" : ctx.Turns[^1].Output;

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static EvalCaseImportResult Refused(string reason) => new([], [reason]);

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,40}$")]
    private static partial Regex IdPattern();
}
