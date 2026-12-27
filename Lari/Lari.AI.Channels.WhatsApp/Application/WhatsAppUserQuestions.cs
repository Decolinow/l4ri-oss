using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>A question of <c>ask_user_question</c> as WhatsApp text, and the contact's reply read back as answers.</summary>
internal static partial class WhatsAppUserQuestions
{
    public static string Format(IReadOnlyList<UserQuestion> questions, WhatsAppOptions options)
    {
        var text = new StringBuilder();
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            if (index > 0)
            {
                text.Append('\n');
            }

            if (questions.Count > 1)
            {
                text.Append('*').Append(index + 1).Append(". ").Append(question.Header).Append("*\n");
            }

            text.Append(question.Question).Append('\n');
            for (var option = 0; option < question.Options.Count; option++)
            {
                var choice = question.Options[option];
                text.Append(option + 1).Append(") ").Append(choice.Label);
                if (choice.Description is { } description)
                {
                    text.Append(" - ").Append(description);
                }

                text.Append('\n');
                if (choice.Preview is { } preview)
                {
                    // The fixed-width block of WhatsApp.
                    text.Append("```\n").Append(preview).Append("\n```\n");
                }
            }
        }

        var hint = questions.Count > 1 ? options.UserQuestionLinesHint
            : questions[0].MultiSelect ? options.UserQuestionMultiChoiceHint
            : options.UserQuestionChoiceHint;
        return text.Append('\n').Append(hint).ToString();
    }

    /// <summary>
    /// Reads a reply: option numbers, an option's label or free text. Several questions take one line each, in order. False when the
    /// reply does not answer: nothing written, a number that is not offered, several numbers for a single choice, or a wrong number of lines.
    /// </summary>
    public static bool TryParseReply(
        IReadOnlyList<UserQuestion> questions, string reply, out IReadOnlyList<UserQuestionAnswer> answers)
    {
        answers = [];
        var lines = questions.Count == 1
            ? [reply.Trim()]
            : reply.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != questions.Count)
        {
            return false;
        }

        var parsed = new List<UserQuestionAnswer>();
        for (var index = 0; index < lines.Length; index++)
        {
            if (ParseLine(questions[index], lines[index]) is not { } answer)
            {
                return false;
            }

            parsed.Add(answer);
        }

        answers = parsed;
        return true;
    }

    private static UserQuestionAnswer? ParseLine(UserQuestion question, string line)
    {
        if (line.Length == 0)
        {
            return null;
        }

        if (Numbers().IsMatch(line))
        {
            var numbers = Number().Matches(line).Select(match => int.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToArray();
            return numbers.All(n => n >= 1 && n <= question.Options.Count) && (question.MultiSelect || numbers.Length == 1)
                ? new UserQuestionAnswer([.. numbers.Order().Select(n => question.Options[n - 1].Label)], null)
                : null;
        }

        if (question.Options.FirstOrDefault(option => string.Equals(option.Label, line, StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            return new UserQuestionAnswer([named.Label], null);
        }

        return line.Length <= UserQuestionRules.MaxOtherLength ? new UserQuestionAnswer([], line) : null;
    }

    [GeneratedRegex(@"^\d{1,2}(?:(?:\s*[,;]\s*|\s+e\s+|\s+and\s+|\s+)\d{1,2})*\s*[.)]?$", RegexOptions.CultureInvariant)]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
