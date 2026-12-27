using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Plans.Domain;

/// <summary>How a done criterion is checked. The agent's own report is never enough.</summary>
public enum DoneCheckKind
{
    /// <summary>A reviewer in a separate context scores the output against a rubric.</summary>
    Rubric,
    /// <summary>A read-only tool is called and its answer compared.</summary>
    ToolCheck,
    /// <summary>A minimum number of artifacts of a kind was delivered.</summary>
    Artifact,
    /// <summary>A person confirms on screen.</summary>
    Human
}

/// <summary>What a tool check expects at its JSON path.</summary>
public enum ToolCheckExpectation
{
    /// <summary>A value is there.</summary>
    Exists,
    /// <summary>The value equals <see cref="DoneCheck.ExpectedValue"/>.</summary>
    Equals,
    /// <summary>The array holds at least <see cref="DoneCheck.MinCount"/> items.</summary>
    CountAtLeast
}

/// <summary>The kind of a delivered artifact.</summary>
public enum PlanArtifactKind
{
    /// <summary>A file.</summary>
    File,
    /// <summary>An image, audio or video.</summary>
    Media,
    /// <summary>A record of a module.</summary>
    Record
}

/// <summary>One done criterion of a task. Only the fields of its <see cref="Kind"/> are used; build it with the factory methods.</summary>
public sealed record DoneCheck
{
    /// <summary>How it is checked.</summary>
    public DoneCheckKind Kind { get; init; }
    /// <summary>The criterion in words, shown to the person and put in the briefing.</summary>
    public string Description { get; init; } = string.Empty;
    /// <summary>Rubric: the criteria.</summary>
    public IReadOnlyList<OutcomeCriterion> Criteria { get; init; } = [];
    /// <summary>Rubric: lowest average score that passes (1 to 10).</summary>
    public double PassScore { get; init; } = 8;
    /// <summary>Rubric: lowest score of any criterion (1 to 10).</summary>
    public int MinCriterionScore { get; init; } = 5;
    /// <summary>Rubric: chat client of the reviewer; <c>null</c> uses the plan's.</summary>
    public string? ChatClientName { get; init; }
    /// <summary>Rubric: model of the reviewer; <c>null</c> uses the plan's verifier model.</summary>
    public string? ModelId { get; init; }
    /// <summary>Tool check: the read-only tool.</summary>
    public string? ToolName { get; init; }
    /// <summary>Tool check: the arguments as a JSON object.</summary>
    public string? ArgumentsJson { get; init; }
    /// <summary>Tool check: the expectation.</summary>
    public ToolCheckExpectation Expectation { get; init; }
    /// <summary>Tool check: the path in the JSON answer, for example <c>$.items</c>.</summary>
    public string? JsonPath { get; init; }
    /// <summary>Tool check: the value for <see cref="ToolCheckExpectation.Equals"/>.</summary>
    public string? ExpectedValue { get; init; }
    /// <summary>Artifact: the kind expected.</summary>
    public PlanArtifactKind ArtifactKind { get; init; }
    /// <summary>Artifact and count checks: the minimum number.</summary>
    public int MinCount { get; init; } = 1;
    /// <summary>Human: the role that may confirm; <c>null</c> with no permission means the plan owner.</summary>
    public string? Role { get; init; }
    /// <summary>Human: the permission that may confirm.</summary>
    public string? Permission { get; init; }

    /// <summary>A rubric check.</summary>
    public static DoneCheck Rubric(string description, params OutcomeCriterion[] criteria)
        => new() { Kind = DoneCheckKind.Rubric, Description = description, Criteria = criteria };

    /// <summary>A read-only tool check.</summary>
    public static DoneCheck ToolCheck(string description, string toolName, string argumentsJson, string jsonPath,
        ToolCheckExpectation expectation = ToolCheckExpectation.Exists, string? expectedValue = null, int minCount = 1)
        => new()
        {
            Kind = DoneCheckKind.ToolCheck, Description = description, ToolName = toolName, ArgumentsJson = argumentsJson,
            JsonPath = jsonPath, Expectation = expectation, ExpectedValue = expectedValue, MinCount = minCount
        };

    /// <summary>An artifact check.</summary>
    public static DoneCheck Artifact(string description, PlanArtifactKind kind, int minCount = 1)
        => new() { Kind = DoneCheckKind.Artifact, Description = description, ArtifactKind = kind, MinCount = minCount };

    /// <summary>A check by a person.</summary>
    public static DoneCheck Human(string description, string? role = null, string? permission = null)
        => new() { Kind = DoneCheckKind.Human, Description = description, Role = role, Permission = permission };

    /// <summary>The first problem with this check, or <c>null</c>. It does not know the tools: see <see cref="PlanValidationContext"/>.</summary>
    public string? Validate() => Kind switch
    {
        DoneCheckKind.Rubric => new AgentOutcome(Criteria, 1, PassScore, MinCriterionScore).Validate(),
        DoneCheckKind.ToolCheck when string.IsNullOrWhiteSpace(ToolName) => "A tool check needs a tool.",
        DoneCheckKind.ToolCheck when string.IsNullOrWhiteSpace(JsonPath) => "A tool check needs a JSON path.",
        DoneCheckKind.ToolCheck when Expectation == ToolCheckExpectation.Equals && ExpectedValue is null => "An equals check needs the expected value.",
        DoneCheckKind.ToolCheck or DoneCheckKind.Artifact when MinCount < 1 => "The minimum count must be at least 1.",
        DoneCheckKind.Human when string.IsNullOrWhiteSpace(Description) => "A human check needs a description.",
        DoneCheckKind.ToolCheck or DoneCheckKind.Artifact or DoneCheckKind.Human => null,
        _ => "Unknown kind of check."
    };
}
