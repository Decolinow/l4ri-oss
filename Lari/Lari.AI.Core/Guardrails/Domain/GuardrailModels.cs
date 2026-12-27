namespace Lari.AI.Core.Guardrails.Domain;

/// <summary>Where in a run a text is checked.</summary>
public enum GuardrailStage
{
    /// <summary>What a person (or a delegating agent) sends to the agent.</summary>
    Input,

    /// <summary>What the model writes: answers and reasoning.</summary>
    Output,

    /// <summary>The arguments of a tool call, before it runs.</summary>
    ToolCall,

    /// <summary>Content that reaches the model from somewhere else: tool results, documents, recalled memory.</summary>
    RetrievedContent,
}

/// <summary>What a check concludes, weakest first: the verdict of an evaluation is the strongest verdict of its findings.</summary>
public enum GuardrailVerdict
{
    /// <summary>Nothing to change.</summary>
    Pass,

    /// <summary>The text goes on with the found spans replaced.</summary>
    Redact,

    /// <summary>A person should look. The text is withheld (a tool call waits for approval) unless the policy says otherwise.</summary>
    Review,

    /// <summary>The text is withheld.</summary>
    Block,
}

/// <summary>The layers, from the cheapest to the most expensive. They run in this order and a <see cref="GuardrailVerdict.Block"/> ends the evaluation.</summary>
public enum GuardrailLayer
{
    /// <summary>Size, invisible and confusable characters, secrets, personal data, deny lists. Local.</summary>
    Deterministic,

    /// <summary>Prompt-injection signals, role markers, URL allow list. Local.</summary>
    Heuristic,

    /// <summary>A typed decision model that answers yes/no questions with probabilities.</summary>
    DecisionModel,

    /// <summary>A language model that reads the text against a rubric.</summary>
    Judge,

    /// <summary>A person, through the review queue or a tool approval.</summary>
    HumanReview,
}

/// <summary>Whether the guardrails act.</summary>
public enum GuardrailMode
{
    /// <summary>Nothing is evaluated. The default.</summary>
    Off,

    /// <summary>Everything is evaluated and recorded; nothing is changed, withheld or queued.</summary>
    Observe,

    /// <summary>Verdicts are applied.</summary>
    Enforce,
}

/// <summary>What a layer that fails or does not answer in time counts as.</summary>
public enum GuardrailFailureMode
{
    /// <summary>The text is blocked. The default.</summary>
    FailClosed,

    /// <summary>The text is sent to review.</summary>
    FailToReview,

    /// <summary>The evaluation goes on as if the layer had found nothing.</summary>
    FailOpen,
}

/// <summary>A part of the evaluated text and what replaces it.</summary>
/// <param name="Start">The first character, as an index into the evaluated text.</param>
/// <param name="Length">The number of characters.</param>
/// <param name="Replacement">What a redaction writes in its place; may be empty.</param>
public sealed record GuardrailSpan(int Start, int Length, string Replacement);

/// <summary>One thing a layer found. It never carries the text it found.</summary>
/// <param name="Code">A stable reason code, such as <c>secret.api_key</c> or <c>injection.instruction_override</c>.</param>
/// <param name="Layer">The layer that found it.</param>
/// <param name="Verdict">What the policy asks for. <see cref="GuardrailVerdict.Pass"/> marks a signal that only informs later layers.</param>
/// <param name="Score">The probability a model gave, when one did.</param>
/// <param name="Span">Where it was found, when the layer knows. A span is always removed from what a remote layer receives.</param>
public sealed record GuardrailFinding(
    string Code,
    GuardrailLayer Layer,
    GuardrailVerdict Verdict,
    double? Score = null,
    GuardrailSpan? Span = null)
{
    /// <summary>A rule whose action is to warn matched: the text goes on, and the person is told.</summary>
    public bool Warns { get; init; }
}

/// <summary>A text to evaluate and where it comes from.</summary>
/// <param name="Stage">The stage of the run.</param>
/// <param name="Content">The text.</param>
/// <param name="TenantId">The tenant whose policy applies.</param>
public sealed record GuardrailRequest(GuardrailStage Stage, string Content, string TenantId)
{
    /// <summary>The id of the agent, when the text belongs to one.</summary>
    public string? AgentId { get; init; }

    /// <summary>The user of the run.</summary>
    public string? UserId { get; init; }

    /// <summary>The run.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The tool, for <see cref="GuardrailStage.ToolCall"/> and for a tool result.</summary>
    public string? ToolName { get; init; }

    /// <summary>Where the conversation happens, such as web, whatsapp, telegram, alexa or api.</summary>
    public string? Channel { get; init; }
}

/// <summary>The result of an evaluation.</summary>
/// <param name="Verdict">What the caller must apply. Always <see cref="GuardrailVerdict.Pass"/> in observe mode.</param>
/// <param name="Content">The text to go on with: redacted when the verdict asks for it, else the evaluated text.</param>
/// <param name="ObservedVerdict">What the layers concluded, whatever the mode.</param>
/// <param name="Findings">Every finding, in the order the layers ran.</param>
public sealed record GuardrailDecision(
    GuardrailVerdict Verdict,
    string Content,
    GuardrailVerdict ObservedVerdict,
    IReadOnlyList<GuardrailFinding> Findings)
{
    /// <summary>True when the text must not be used: the verdict is review or block.</summary>
    public bool Withholds => Verdict is GuardrailVerdict.Review or GuardrailVerdict.Block;

    /// <summary>The distinct reason codes of the findings that asked for more than a signal, strongest first.</summary>
    public IReadOnlyList<string> ReasonCodes => Findings
        .Where(finding => finding.Verdict != GuardrailVerdict.Pass)
        .OrderByDescending(finding => finding.Verdict)
        .Select(finding => finding.Code)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>The decision that changes nothing.</summary>
    public static GuardrailDecision Unchanged(string content) => new(GuardrailVerdict.Pass, content, GuardrailVerdict.Pass, []);
}
