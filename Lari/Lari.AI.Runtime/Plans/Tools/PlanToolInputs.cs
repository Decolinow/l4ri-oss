using System.Text.Json.Serialization;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Plans.Tools;

/// <summary>Who does a task, as the planner writes it.</summary>
public sealed class PlanAssigneeInput
{
    /// <summary><c>agent</c>, <c>self</c> or <c>human</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }
    /// <summary>The agent id, for <c>agent</c>.</summary>
    [JsonPropertyName("agentId")]
    public string? AgentId { get; init; }
    /// <summary>The role, for <c>human</c>.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }
}

/// <summary>One rubric criterion, as the planner writes it.</summary>
public sealed class PlanCriterionInput
{
    /// <summary>Short name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }
    /// <summary>What the reviewer checks.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

/// <summary>One done criterion, as the planner writes it.</summary>
public sealed class PlanDoneCheckInput
{
    /// <summary><c>rubric</c>, <c>tool_check</c>, <c>artifact</c> or <c>human</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }
    /// <summary>The criterion in words.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }
    /// <summary>Rubric: the criteria.</summary>
    [JsonPropertyName("criteria")]
    public IReadOnlyList<PlanCriterionInput>? Criteria { get; init; }
    /// <summary>Rubric: lowest average score that passes.</summary>
    [JsonPropertyName("passScore")]
    public double? PassScore { get; init; }
    /// <summary>Tool check: the read-only tool.</summary>
    [JsonPropertyName("toolName")]
    public string? ToolName { get; init; }
    /// <summary>Tool check: the arguments as a JSON object in a string.</summary>
    [JsonPropertyName("argumentsJson")]
    public string? ArgumentsJson { get; init; }
    /// <summary>Tool check: path in the JSON answer.</summary>
    [JsonPropertyName("jsonPath")]
    public string? JsonPath { get; init; }
    /// <summary>Tool check: <c>exists</c>, <c>equals</c> or <c>count_at_least</c>.</summary>
    [JsonPropertyName("expectation")]
    public string? Expectation { get; init; }
    /// <summary>Tool check: value for <c>equals</c>.</summary>
    [JsonPropertyName("expectedValue")]
    public string? ExpectedValue { get; init; }
    /// <summary>Artifact: <c>file</c>, <c>media</c> or <c>record</c>.</summary>
    [JsonPropertyName("artifactKind")]
    public string? ArtifactKind { get; init; }
    /// <summary>Artifact and count checks: minimum number.</summary>
    [JsonPropertyName("minCount")]
    public int? MinCount { get; init; }
    /// <summary>Human: the role that may confirm.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }
}

/// <summary>One task, as the planner writes it.</summary>
public sealed class PlanTaskInput
{
    /// <summary>Short stable id, for example <c>t3</c>.</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }
    /// <summary>Title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }
    /// <summary>What to do.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }
    /// <summary>Ids of the tasks that must finish first.</summary>
    [JsonPropertyName("dependsOn")]
    public IReadOnlyList<string>? DependsOn { get; init; }
    /// <summary>Who does it.</summary>
    [JsonPropertyName("assignee")]
    public PlanAssigneeInput? Assignee { get; init; }
    /// <summary>Done criteria, at least one.</summary>
    [JsonPropertyName("doneWhen")]
    public IReadOnlyList<PlanDoneCheckInput>? DoneWhen { get; init; }
    /// <summary>Estimated cost in USD.</summary>
    [JsonPropertyName("estimatedUsd")]
    public decimal? EstimatedUsd { get; init; }
    /// <summary>A resource used by one task at a time, for example <c>gpu</c>.</summary>
    [JsonPropertyName("exclusiveResource")]
    public string? ExclusiveResource { get; init; }
    /// <summary>A model the assignee allows.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; init; }
    /// <summary><c>none</c>, <c>low</c>, <c>medium</c>, <c>high</c> or <c>extrahigh</c>.</summary>
    [JsonPropertyName("effort")]
    public string? Effort { get; init; }
}

/// <summary>The rubric of the whole plan.</summary>
public sealed class PlanOutcomeInput
{
    /// <summary>The criteria.</summary>
    [JsonPropertyName("criteria")]
    public IReadOnlyList<PlanCriterionInput>? Criteria { get; init; }
}

/// <summary>One change of <c>plan_update</c>.</summary>
public sealed class PlanOperationInput
{
    /// <summary><c>add_task</c>, <c>edit_task</c>, <c>split_task</c>, <c>reassign</c>, <c>skip_task</c> or <c>set_dependencies</c>.</summary>
    [JsonPropertyName("op")]
    public string? Op { get; init; }
    /// <summary>The task changed; not used by <c>add_task</c>.</summary>
    [JsonPropertyName("taskId")]
    public string? TaskId { get; init; }
    /// <summary>The new task of <c>add_task</c>.</summary>
    [JsonPropertyName("task")]
    public PlanTaskInput? Task { get; init; }
    /// <summary>The parts of <c>split_task</c>.</summary>
    [JsonPropertyName("subtasks")]
    public IReadOnlyList<PlanTaskInput>? Subtasks { get; init; }
    /// <summary>New title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }
    /// <summary>New instructions.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }
    /// <summary>New done criteria.</summary>
    [JsonPropertyName("doneWhen")]
    public IReadOnlyList<PlanDoneCheckInput>? DoneWhen { get; init; }
    /// <summary>New model.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; init; }
    /// <summary>New reasoning effort.</summary>
    [JsonPropertyName("effort")]
    public string? Effort { get; init; }
    /// <summary>New estimate.</summary>
    [JsonPropertyName("estimatedUsd")]
    public decimal? EstimatedUsd { get; init; }
    /// <summary>New assignee of <c>reassign</c>.</summary>
    [JsonPropertyName("assignee")]
    public PlanAssigneeInput? Assignee { get; init; }
    /// <summary>New dependencies of <c>set_dependencies</c>.</summary>
    [JsonPropertyName("dependsOn")]
    public IReadOnlyList<string>? DependsOn { get; init; }
    /// <summary>Why <c>skip_task</c> leaves the task out.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>Limits of <c>plan_start</c>; each one can only lower the organization's default.</summary>
public sealed class PlanLimitsInput
{
    /// <summary>Most the plan may spend, in USD.</summary>
    [JsonPropertyName("maxCostUsd")]
    public decimal? MaxCostUsd { get; init; }
    /// <summary>Longest time the plan may run, in minutes.</summary>
    [JsonPropertyName("maxDurationMinutes")]
    public int? MaxDurationMinutes { get; init; }
    /// <summary>Most tasks.</summary>
    [JsonPropertyName("maxTasks")]
    public int? MaxTasks { get; init; }
    /// <summary>Most tasks at the same time.</summary>
    [JsonPropertyName("maxParallelTasks")]
    public int? MaxParallelTasks { get; init; }
}

/// <summary>A delivered artifact of <c>task_report</c>.</summary>
public sealed class PlanArtifactInput
{
    /// <summary><c>file</c>, <c>media</c> or <c>record</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }
    /// <summary>Its id in its own store.</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }
    /// <summary>A readable name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }
    /// <summary>The media type.</summary>
    [JsonPropertyName("mediaType")]
    public string? MediaType { get; init; }
}

// Turns model input into domain values; a wrong value is a PlanRuleException with a stable code.
internal static class PlanToolInputReader
{
    public static PlanTask Task(PlanTaskInput? input)
    {
        if (input?.Id is not { Length: > 0 } id) throw Invalid("Every task needs an id.");
        return new PlanTask(id, input.Title ?? string.Empty, input.Instructions ?? string.Empty, Assignee(input.Assignee))
        {
            DependsOn = input.DependsOn ?? [],
            DoneWhen = Checks(input.DoneWhen) ?? [],
            EstimatedUsd = input.EstimatedUsd ?? 0,
            ExclusiveResource = Blank(input.ExclusiveResource),
            ModelOverride = Blank(input.Model),
            Effort = Effort(input.Effort)
        };
    }

    public static PlanAssignee Assignee(PlanAssigneeInput? input)
        => input?.Kind?.ToLowerInvariant() switch
        {
            "agent" => Guid.TryParse(input.AgentId, out var id) ? PlanAssignee.Agent(id) : throw Invalid("An agent assignee needs an agentId from plan_list_agents."),
            "self" => PlanAssignee.Self,
            "human" => new PlanAssignee(PlanAssigneeKind.Human, Role: input.Role),
            _ => throw Invalid("assignee.kind must be agent, self or human.")
        };

    public static IReadOnlyList<DoneCheck>? Checks(IReadOnlyList<PlanDoneCheckInput>? inputs) => inputs?.Select(Check).ToList();

    private static DoneCheck Check(PlanDoneCheckInput input)
    {
        var kind = input?.Kind?.ToLowerInvariant() switch
        {
            "rubric" => DoneCheckKind.Rubric,
            "tool_check" => DoneCheckKind.ToolCheck,
            "artifact" => DoneCheckKind.Artifact,
            "human" => DoneCheckKind.Human,
            _ => throw Invalid("doneWhen.kind must be rubric, tool_check, artifact or human.")
        };
        return new DoneCheck
        {
            Kind = kind,
            Description = input!.Description ?? string.Empty,
            Criteria = Criteria(input.Criteria),
            PassScore = input.PassScore ?? 8,
            ToolName = input.ToolName,
            ArgumentsJson = input.ArgumentsJson,
            JsonPath = input.JsonPath,
            Expectation = input.Expectation?.ToLowerInvariant() switch
            {
                null or "exists" => ToolCheckExpectation.Exists,
                "equals" => ToolCheckExpectation.Equals,
                "count_at_least" => ToolCheckExpectation.CountAtLeast,
                _ => throw Invalid("expectation must be exists, equals or count_at_least.")
            },
            ExpectedValue = input.ExpectedValue,
            ArtifactKind = kind == DoneCheckKind.Artifact ? ArtifactKind(input.ArtifactKind) : default,
            MinCount = input.MinCount ?? 1,
            Role = input.Role
        };
    }

    public static PlanArtifactKind ArtifactKind(string? value)
        => value?.ToLowerInvariant() switch
        {
            "file" => PlanArtifactKind.File,
            "media" => PlanArtifactKind.Media,
            "record" => PlanArtifactKind.Record,
            _ => throw Invalid("An artifact kind must be file, media or record.")
        };

    public static IReadOnlyList<OutcomeCriterion> Criteria(IReadOnlyList<PlanCriterionInput>? inputs)
        => inputs?.Select(c => new OutcomeCriterion(c?.Name ?? string.Empty, c?.Description ?? string.Empty)).ToList() ?? [];

    public static PlanOperation Operation(PlanOperationInput? input)
    {
        var kind = input?.Op?.ToLowerInvariant() switch
        {
            "add_task" => PlanOperationKind.AddTask,
            "edit_task" => PlanOperationKind.EditTask,
            "split_task" => PlanOperationKind.SplitTask,
            "reassign" => PlanOperationKind.Reassign,
            "skip_task" => PlanOperationKind.SkipTask,
            "set_dependencies" => PlanOperationKind.SetDependencies,
            _ => throw Invalid("op must be add_task, edit_task, split_task, reassign, skip_task or set_dependencies.")
        };
        return new PlanOperation(kind, input!.TaskId)
        {
            Task = kind == PlanOperationKind.AddTask ? Task(input.Task) : null,
            Subtasks = input.Subtasks?.Select(Task).ToList(),
            Title = input.Title,
            Instructions = input.Instructions,
            DoneWhen = Checks(input.DoneWhen),
            ModelOverride = Blank(input.Model),
            Effort = Effort(input.Effort),
            EstimatedUsd = input.EstimatedUsd,
            Assignee = input.Assignee is null ? null : Assignee(input.Assignee),
            DependsOn = input.DependsOn,
            Reason = input.Reason
        };
    }

    private static ReasoningEffort? Effort(string? value)
        => string.IsNullOrWhiteSpace(value) ? null
            : Enum.TryParse<ReasoningEffort>(value, ignoreCase: true, out var effort) && Enum.IsDefined(effort) ? effort
            : throw Invalid("effort must be one of: " + string.Join(", ", Enum.GetNames<ReasoningEffort>()).ToLowerInvariant() + ".");

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public static PlanRuleException Invalid(string message) => new("invalid_input", message);
}
