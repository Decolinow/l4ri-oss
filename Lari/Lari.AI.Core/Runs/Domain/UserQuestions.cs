using System.Text.Encodings.Web;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>One choice offered with a <see cref="UserQuestion"/>.</summary>
/// <param name="Label">The short text of the choice; an answer names it.</param>
/// <param name="Description">What choosing it means; null when the label says it all.</param>
public sealed record UserQuestionOption(string Label, string? Description)
{
    /// <summary>Plain text shown beside the choice in a fixed-width font, such as a sample or a layout; null when none. Never markup.</summary>
    public string? Preview { get; init; }
}

/// <summary>One question the agent asks the user. Every text is plain text.</summary>
/// <param name="Header">A very short title.</param>
/// <param name="Question">The question.</param>
/// <param name="MultiSelect">True when more than one option may be chosen.</param>
/// <param name="Options">The choices, in the order shown. A free answer (<c>Other</c>) is always possible and is not listed here.</param>
public sealed record UserQuestion(string Header, string Question, bool MultiSelect, IReadOnlyList<UserQuestionOption> Options);

/// <summary>The answer to one <see cref="UserQuestion"/>. It is user input: it is stored with the run and never logged.</summary>
/// <param name="Selected">The labels of the chosen options.</param>
/// <param name="Other">The free answer; null when none.</param>
public sealed record UserQuestionAnswer(IReadOnlyList<string> Selected, string? Other);

/// <summary>How a pending question ended.</summary>
public enum UserQuestionStatus
{
    /// <summary>The user answered.</summary>
    Answered,
    /// <summary>The user skipped the question, or sent a new message instead.</summary>
    Dismissed,
    /// <summary>Nobody answered in time.</summary>
    Expired
}

/// <summary>What was recorded for a pending question. Only the first response is kept.</summary>
/// <param name="Status">How the question ended.</param>
/// <param name="Answers">The answers in question order; empty unless <paramref name="Status"/> is <see cref="UserQuestionStatus.Answered"/>.</param>
public sealed record UserQuestionResponse(UserQuestionStatus Status, IReadOnlyList<UserQuestionAnswer> Answers);

/// <summary>The questions a paused run waits on, kept in its <see cref="ToolCallCheckpoint"/>.</summary>
/// <param name="CallId">Id of the tool call that asked.</param>
/// <param name="Questions">The questions, in the order asked.</param>
/// <param name="ExpiresAt">When the question expires without an answer.</param>
public sealed record PendingUserQuestion(string CallId, IReadOnlyList<UserQuestion> Questions, DateTimeOffset ExpiresAt)
{
    /// <summary>The recorded response; null while the question is open.</summary>
    public UserQuestionResponse? Response { get; init; }
}

/// <summary>An answer that does not fit the questions asked.</summary>
public sealed class UserQuestionAnswerException : ArgumentException
{
    /// <summary>Creates the exception from the problems found.</summary>
    public UserQuestionAnswerException(IReadOnlyList<string> errors)
        : base(string.Join(" ", errors))
    {
        Errors = errors;
    }

    /// <summary>One sentence per problem. They name questions by position, never quoting the answer.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>Limits and defaults of user questions.</summary>
public sealed record UserQuestionOptions
{
    /// <summary>Whether agents that list the tool may ask at all. Default true.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>How many times one delegation tree may ask. Default 3.</summary>
    public int MaxPerRun { get; init; } = 3;
    /// <summary>Minutes a question stays open before it expires. Default 1440.</summary>
    public int TimeoutMinutes { get; init; } = 1440;
}

/// <summary>How long a run may wait for the approval of a tool call.</summary>
public sealed record ToolApprovalOptions
{
    /// <summary>Minutes a pending tool approval stays open before its run is ended and a late decision is refused. Default 10080 (7 days); 0 means no expiry.</summary>
    public int TimeoutMinutes { get; init; } = 10080;

    /// <summary>The expiry as a duration; <see cref="TimeSpan.Zero"/> when approvals never expire.</summary>
    public TimeSpan Timeout => TimeSpan.FromMinutes(Math.Max(0, TimeoutMinutes));

    /// <summary>The message of an approval refused because the tenant requires another person to decide.</summary>
    public const string SecondPersonRequired = "This tenant requires a second person: the user who requested the action cannot approve it.";

    /// <summary>
    /// Tenants where no approval is accepted from the user who requested it, whatever the risk of the tool; <c>*</c> means every tenant.
    /// Default empty (only privileged tools need another person). Rejecting is always allowed.
    /// </summary>
    public IReadOnlyList<string> SecondPersonTenants { get; init; } = [];

    /// <summary>
    /// The backup approver of each tenant (tenant id to user id), for the privileged calls of the only person who could approve
    /// them. The backup never decides their own request and types an authenticator code each time. Empty by default, and set only
    /// by the host's configuration, so nothing inside the application can name one.
    /// </summary>
    public IReadOnlyDictionary<string, string> BackupApprovers { get; init; } = new Dictionary<string, string>();

    /// <summary>The user configured as the backup approver of the tenant; null when none.</summary>
    public string? BackupApproverOf(string? tenantId)
        => BackupApprovers.FirstOrDefault(entry => string.Equals(entry.Key, tenantId, StringComparison.OrdinalIgnoreCase))
            .Value is { Length: > 0 } user ? user : null;

    /// <summary>Whether <see cref="SecondPersonTenants"/> covers the tenant.</summary>
    public bool RequiresSecondPerson(string? tenantId)
        => SecondPersonTenants.Any(entry => entry == "*" || string.Equals(entry, tenantId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="decidedBy"/> may not approve what <paramref name="requestedBy"/> asked for in this tenant.</summary>
    public bool RefusesApprover(string? tenantId, string? requestedBy, string? decidedBy)
        => RequiresSecondPerson(tenantId) && string.Equals(requestedBy, decidedBy, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The built-in <c>ask_user_question</c> tool. It asks a choice; it never approves a tool call or grants a permission.</summary>
public static class UserQuestionTool
{
    /// <summary>Name of the tool.</summary>
    public const string Name = "ask_user_question";

    /// <summary>What the model is told about the tool.</summary>
    public const string Description =
        "Asks the user one to four multiple-choice questions and waits for the answers. The user can always type a free answer instead, so do not add an 'Other' option. "
        + "Ask only when the answer changes what happens next and cannot be found or defaulted. Put the recommended option first and mark it '(Recommended)', with that word in the language of the conversation, such as '(Recomendado)' in Portuguese. "
        + "Make each question understandable on its own. Never ask for passwords, keys or tokens. An answer is not an approval of any tool call.";

    /// <summary>The JSON Schema of the arguments.</summary>
    public static readonly string InputSchemaJson = """
        {"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":4,"items":{"type":"object","properties":{"header":{"type":"string","maxLength":16,"description":"Very short title, up to 16 characters."},"question":{"type":"string","maxLength":500},"multiSelect":{"type":"boolean","default":false},"options":{"type":"array","minItems":2,"maxItems":4,"items":{"type":"object","properties":{"label":{"type":"string","maxLength":60},"description":{"type":"string","maxLength":200},"preview":{"type":"string","maxLength":1000,"description":"Optional plain text shown beside the option in a fixed-width font, to compare samples or layouts. Never markup."}},"required":["label"],"additionalProperties":false}}},"required":["header","question","options"],"additionalProperties":false}}},"required":["questions"],"additionalProperties":false}
        """;

    /// <summary>The descriptor a host can put on an agent to offer the tool.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        Name,
        Description,
        [new ToolParameterDescriptor("questions", "The questions to ask.", "array", true)])
    {
        Annotation = "Asking you a question",
        RequiredPermissions = [LariPermissions.ToolsExecute],
        InputSchemaJson = InputSchemaJson
    };
}

/// <summary>The rules of the arguments and of the answers of <see cref="UserQuestionTool"/>.</summary>
public static class UserQuestionRules
{
    /// <summary>Most questions in one call.</summary>
    public const int MaxQuestions = 4;
    /// <summary>Fewest options of a question.</summary>
    public const int MinOptions = 2;
    /// <summary>Most options of a question.</summary>
    public const int MaxOptions = 4;
    /// <summary>Longest header.</summary>
    public const int MaxHeaderLength = 16;
    /// <summary>Longest question.</summary>
    public const int MaxQuestionLength = 500;
    /// <summary>Longest option label.</summary>
    public const int MaxLabelLength = 60;
    /// <summary>Longest option description.</summary>
    public const int MaxDescriptionLength = 200;
    /// <summary>Longest option preview.</summary>
    public const int MaxPreviewLength = 1000;
    /// <summary>Longest free answer.</summary>
    public const int MaxOtherLength = 2000;

    private const string OtherLabel = "Other";

    private static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Reads the questions from the arguments of a call. False with <paramref name="problem"/> when a rule is broken.</summary>
    public static bool TryParse(string argumentsJson, out IReadOnlyList<UserQuestion> questions, out string problem)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);
        questions = [];
        problem = string.Empty;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            problem = "The arguments are not a JSON object.";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("questions", out var list)
                || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() is < 1 or > MaxQuestions)
            {
                problem = $"'questions' must be an array of 1 to {MaxQuestions} questions.";
                return false;
            }

            var parsed = new List<UserQuestion>();
            var position = 0;
            foreach (var item in list.EnumerateArray())
            {
                position++;
                if (ParseQuestion(item, position, out problem) is not { } question)
                {
                    return false;
                }

                parsed.Add(question);
            }

            questions = parsed;
            return true;
        }
    }

    private static UserQuestion? ParseQuestion(JsonElement item, int position, out string problem)
    {
        var where = $"Question {position}";
        if (item.ValueKind != JsonValueKind.Object)
        {
            problem = $"{where} must be an object.";
            return null;
        }

        // A header is only a title: a model that writes a long one gets it cut rather than its whole call refused.
        if (!TryText(item, "header", int.MaxValue, out var header))
        {
            problem = $"{where} needs a 'header'.";
            return null;
        }

        header = Shorten(header, MaxHeaderLength);

        if (!TryText(item, "question", MaxQuestionLength, out var text))
        {
            problem = $"{where} needs a 'question' of 1 to {MaxQuestionLength} characters.";
            return null;
        }

        var multiSelect = false;
        if (item.TryGetProperty("multiSelect", out var multi) && multi.ValueKind != JsonValueKind.Null)
        {
            if (multi.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                problem = $"{where}: 'multiSelect' must be true or false.";
                return null;
            }

            multiSelect = multi.GetBoolean();
        }

        if (!item.TryGetProperty("options", out var options)
            || options.ValueKind != JsonValueKind.Array
            || options.GetArrayLength() is < MinOptions or > MaxOptions)
        {
            problem = $"{where} needs {MinOptions} to {MaxOptions} 'options'.";
            return null;
        }

        var parsed = new List<UserQuestionOption>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !TryText(option, "label", MaxLabelLength, out var label))
            {
                problem = $"{where}: every option needs a 'label' of 1 to {MaxLabelLength} characters.";
                return null;
            }

            if (string.Equals(label.TrimEnd('.', ':', '\u2026'), OtherLabel, StringComparison.OrdinalIgnoreCase))
            {
                problem = $"{where}: an option labelled '{OtherLabel}' is not allowed, because the free answer is added automatically.";
                return null;
            }

            if (!labels.Add(label))
            {
                problem = $"{where}: option labels must be unique.";
                return null;
            }

            string? description = null;
            if (option.TryGetProperty("description", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > MaxDescriptionLength)
                {
                    problem = $"{where}: an option 'description' is text of up to {MaxDescriptionLength} characters.";
                    return null;
                }

                description = value.GetString()!.Trim() is { Length: > 0 } trimmed ? trimmed : null;
            }

            string? preview = null;
            if (option.TryGetProperty("preview", out var sample) && sample.ValueKind != JsonValueKind.Null)
            {
                if (sample.ValueKind != JsonValueKind.String || sample.GetString()!.Length > MaxPreviewLength)
                {
                    problem = $"{where}: an option 'preview' is text of up to {MaxPreviewLength} characters.";
                    return null;
                }

                // Leading spaces are part of a layout; only blank lines around it are dropped.
                var lines = sample.GetString()!.Replace("\r\n", "\n").TrimEnd().TrimStart('\n');
                preview = lines.Length > 0 ? lines : null;
            }

            parsed.Add(new UserQuestionOption(label, description) { Preview = preview });
        }

        problem = string.Empty;
        return new UserQuestion(header, text, multiSelect, parsed);
    }

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        // Never cut a surrogate pair in half.
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length].TrimEnd();
    }

    private static bool TryText(JsonElement item, string property, int maxLength, out string text)
    {
        text = item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : string.Empty;
        return text.Length > 0 && text.Length <= maxLength;
    }

    /// <summary>
    /// Checks the answers against the questions and returns them trimmed. Throws <see cref="UserQuestionAnswerException"/> when they do
    /// not fit: one answer per question, at least one selection or a free answer, exactly one of the two without multiple selection,
    /// and only labels that were offered.
    /// </summary>
    public static IReadOnlyList<UserQuestionAnswer> Validate(
        IReadOnlyList<UserQuestion> questions,
        IReadOnlyList<UserQuestionAnswer>? answers)
    {
        ArgumentNullException.ThrowIfNull(questions);
        if (answers is null || answers.Count != questions.Count)
        {
            throw new UserQuestionAnswerException([$"Send one answer for each of the {questions.Count} question(s), in order."]);
        }

        var errors = new List<string>();
        var normalized = new List<UserQuestionAnswer>();
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            var where = $"Question {index + 1}";
            var selected = answers[index]?.Selected?.ToArray() ?? [];
            var other = answers[index]?.Other?.Trim() is { Length: > 0 } text ? text : null;
            var choices = selected.Length + (other is null ? 0 : 1);
            if (choices == 0)
            {
                errors.Add($"{where} has no answer.");
            }
            else if (!question.MultiSelect && choices > 1)
            {
                errors.Add($"{where} takes one answer only.");
            }

            if (selected.Any(label => !question.Options.Any(option => string.Equals(option.Label, label, StringComparison.Ordinal)))
                || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length)
            {
                errors.Add($"{where}: 'selected' takes offered labels, each once.");
            }

            if (other?.Length > MaxOtherLength)
            {
                errors.Add($"{where}: the free answer is longer than {MaxOtherLength} characters.");
            }

            normalized.Add(new UserQuestionAnswer(selected, other));
        }

        return errors.Count == 0 ? normalized : throw new UserQuestionAnswerException(errors);
    }

    /// <summary>The tool result the model reads.</summary>
    public static string FormatResult(IReadOnlyList<UserQuestion> questions, UserQuestionResponse response)
    {
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentNullException.ThrowIfNull(response);
        return response.Status == UserQuestionStatus.Answered
            ? JsonSerializer.Serialize(
                new
                {
                    status = StatusName(response.Status),
                    answers = response.Answers.Select((answer, index) => new
                    {
                        header = questions[index].Header,
                        selected = answer.Selected,
                        other = answer.Other
                    })
                },
                ResultJson)
            : JsonSerializer.Serialize(
                new
                {
                    status = StatusName(response.Status),
                    message = "The user did not answer. Continue with a sensible default, or stop and say what you need."
                },
                ResultJson);
    }

    /// <summary>The wire name of a status: <c>answered</c>, <c>dismissed</c> or <c>expired</c>.</summary>
    public static string StatusName(UserQuestionStatus status)
        => status switch
        {
            UserQuestionStatus.Answered => "answered",
            UserQuestionStatus.Dismissed => "dismissed",
            _ => "expired"
        };
}
