namespace Lari.AI.Core.Guardrails.Domain;

/// <summary>How the pattern of a rule is compared.</summary>
public enum GuardrailRuleKind
{
    /// <summary>The pattern anywhere, compared without case, accents or disguises.</summary>
    Phrase,

    /// <summary>The pattern as a whole word, compared without case, accents or disguises.</summary>
    Word,

    /// <summary>A regular expression without backtracking, over the text without case, accents or look-alike letters.</summary>
    Pattern,
}

/// <summary>What a rule asks for when it matches.</summary>
public enum GuardrailRuleAction
{
    /// <summary>Only recorded.</summary>
    Log,

    /// <summary>Recorded and pointed out to the person who manages the rules; the text goes on.</summary>
    Warn,

    /// <summary>The found part is hidden.</summary>
    Redact,

    /// <summary>A person looks first.</summary>
    Hold,

    /// <summary>The text is withheld.</summary>
    Block,

    /// <summary>A tool call waits for approval.</summary>
    RequireApproval,
}

/// <summary>How much a rule matters. It orders lists and numbers; it does not change the action.</summary>
public enum GuardrailRuleSeverity
{
    /// <summary>Low.</summary>
    Low,

    /// <summary>Medium.</summary>
    Medium,

    /// <summary>High.</summary>
    High,

    /// <summary>Critical.</summary>
    Critical,
}

/// <summary>Who wrote a rule.</summary>
public enum GuardrailRuleOrigin
{
    /// <summary>A person.</summary>
    Manual,

    /// <summary>An accepted suggestion.</summary>
    Suggestion,

    /// <summary>An imported list.</summary>
    Imported,
}

/// <summary>A rule of a tenant: what to look for, where, for whom and what to do.</summary>
public sealed record GuardrailRule
{
    /// <summary>A stable id, reported as <c>custom.&lt;id&gt;</c>.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>A name a person recognises.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>How <see cref="Pattern"/> is compared.</summary>
    public GuardrailRuleKind Kind { get; init; }

    /// <summary>The text or expression.</summary>
    public string Pattern { get; init; } = string.Empty;

    /// <summary>The stages it applies to.</summary>
    public IReadOnlyList<GuardrailStage> Stages { get; init; } = [];

    /// <summary>The agents it applies to; empty means all.</summary>
    public IReadOnlyList<string> Agents { get; init; } = [];

    /// <summary>The channels it applies to; empty means all.</summary>
    public IReadOnlyList<string> Channels { get; init; } = [];

    /// <summary>What a match asks for.</summary>
    public GuardrailRuleAction Action { get; init; }

    /// <summary>How much it matters.</summary>
    public GuardrailRuleSeverity Severity { get; init; } = GuardrailRuleSeverity.Medium;

    /// <summary>Exact phrases that, found around a match, make this rule not apply to it.</summary>
    public IReadOnlyList<string> Exceptions { get; init; } = [];

    /// <summary>Whether the rule is used.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Why it exists.</summary>
    public string? Note { get; init; }

    /// <summary>Who wrote it.</summary>
    public GuardrailRuleOrigin Origin { get; init; }
}

/// <summary>A text and the answer the judge should give for it.</summary>
public sealed record GuardrailJudgeExample
{
    /// <summary>The text.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>The right verdict.</summary>
    public GuardrailVerdict Expected { get; init; }
}
