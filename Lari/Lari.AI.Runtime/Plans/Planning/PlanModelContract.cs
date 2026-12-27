using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>The JSON the planner answers with. Every field is required; an empty value means "not used".</summary>
internal static class PlanModelContract
{
    private const string Criteria =
        """{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"description":{"type":"string"}},"required":["name","description"],"additionalProperties":false}}""";

    private const string DoneWhen =
        """{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["rubric","tool_check","artifact","human"]},"description":{"type":"string"},"criteria":"""
        + Criteria +
        ""","toolName":{"type":"string"},"argumentsJson":{"type":"string"},"jsonPath":{"type":"string"},"expectation":{"type":"string","enum":["exists","equals","count_at_least"]},"expectedValue":{"type":"string"},"artifactKind":{"type":"string","enum":["file","media","record"]},"minCount":{"type":"integer"},"role":{"type":"string"}},"required":["kind","description","criteria","toolName","argumentsJson","jsonPath","expectation","expectedValue","artifactKind","minCount","role"],"additionalProperties":false}}""";

    private const string Assignee =
        """{"type":"object","properties":{"kind":{"type":"string","enum":["none","agent","self","human"]},"agentId":{"type":"string"},"role":{"type":"string"}},"required":["kind","agentId","role"],"additionalProperties":false}""";

    private const string Strings = """{"type":"array","items":{"type":"string"}}""";

    private const string Tasks =
        """{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"},"instructions":{"type":"string"},"dependsOn":"""
        + Strings + ""","assignee":""" + Assignee + ""","doneWhen":""" + DoneWhen +
        ""","exclusiveResource":{"type":"string"},"model":{"type":"string"},"estimatedUsd":{"type":"number"}},"required":["id","title","instructions","dependsOn","assignee","doneWhen","exclusiveResource","model","estimatedUsd"],"additionalProperties":false}}""";

    public static ChatResponseFormat PlanFormat { get; } = Format("work_plan",
        """{"type":"object","properties":{"title":{"type":"string"},"tasks":""" + Tasks + ""","outcome":""" + Criteria
        + """},"required":["title","tasks","outcome"],"additionalProperties":false}""");

    public static ChatResponseFormat ReplanFormat { get; } = Format("plan_changes",
        """{"type":"object","properties":{"reason":{"type":"string"},"operations":{"type":"array","items":{"type":"object","properties":{"op":{"type":"string","enum":["add_task","edit_task","split_task","reassign","skip_task","set_dependencies"]},"taskId":{"type":"string"},"reason":{"type":"string"},"tasks":"""
        + Tasks + ""","title":{"type":"string"},"instructions":{"type":"string"},"doneWhen":""" + DoneWhen + ""","assignee":""" + Assignee
        + ""","dependsOn":""" + Strings +
        ""","estimatedUsd":{"type":"number"}},"required":["op","taskId","reason","tasks","title","instructions","doneWhen","assignee","dependsOn","estimatedUsd"],"additionalProperties":false}}},"required":["reason","operations"],"additionalProperties":false}""");

    private static ChatResponseFormat Format(string name, string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return ChatResponseFormat.ForJsonSchema(document.RootElement.Clone(), name);
    }

    public static string Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string? Optional(JsonElement element, string name) => Text(element, name) is { Length: > 0 } text ? text : null;

    private static decimal Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : 0;

    private static IEnumerable<JsonElement> Items(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : Enumerable.Empty<JsonElement>();

    private static List<string> Words(JsonElement element, string name)
        => Items(element, name).Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).Where(s => s.Length > 0).ToList();

    public static AgentOutcome? Outcome(JsonElement root)
    {
        var criteria = ReadCriteria(root, "outcome");
        return criteria.Count == 0 ? null : new AgentOutcome(criteria);
    }

    private static List<OutcomeCriterion> ReadCriteria(JsonElement element, string name)
        => Items(element, name).Select(c => new OutcomeCriterion(Text(c, "name"), Text(c, "description"))).ToList();

    public static List<PlanTask> ReadTasks(JsonElement element, string name)
        => Items(element, name).Select(t => new PlanTask(Text(t, "id"), Text(t, "title"), Text(t, "instructions"),
            ReadAssignee(t) ?? new PlanAssignee(PlanAssigneeKind.Agent))
        {
            DependsOn = Words(t, "dependsOn"),
            DoneWhen = ReadChecks(t),
            ExclusiveResource = Optional(t, "exclusiveResource"),
            ModelOverride = Optional(t, "model"),
            EstimatedUsd = Number(t, "estimatedUsd")
        }).ToList();

    // An agent id that is not a GUID stays null, which the validator reports.
    private static PlanAssignee? ReadAssignee(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("assignee", out var assignee)) return null;
        return Text(assignee, "kind") switch
        {
            "agent" => new PlanAssignee(PlanAssigneeKind.Agent, Guid.TryParse(Text(assignee, "agentId"), out var id) ? id : null),
            "self" => PlanAssignee.Self,
            "human" => PlanAssignee.Human(Text(assignee, "role")),
            _ => null
        };
    }

    private static List<DoneCheck> ReadChecks(JsonElement element)
        => Items(element, "doneWhen").Select(c => new DoneCheck
        {
            Kind = Text(c, "kind") switch
            {
                "tool_check" => DoneCheckKind.ToolCheck,
                "artifact" => DoneCheckKind.Artifact,
                "human" => DoneCheckKind.Human,
                _ => DoneCheckKind.Rubric
            },
            Description = Text(c, "description"),
            Criteria = ReadCriteria(c, "criteria"),
            ToolName = Optional(c, "toolName"),
            ArgumentsJson = Optional(c, "argumentsJson") ?? "{}",
            JsonPath = Optional(c, "jsonPath"),
            Expectation = Text(c, "expectation") switch
            {
                "equals" => ToolCheckExpectation.Equals,
                "count_at_least" => ToolCheckExpectation.CountAtLeast,
                _ => ToolCheckExpectation.Exists
            },
            ExpectedValue = Optional(c, "expectedValue"),
            ArtifactKind = Text(c, "artifactKind") switch
            {
                "media" => PlanArtifactKind.Media,
                "record" => PlanArtifactKind.Record,
                _ => PlanArtifactKind.File
            },
            MinCount = (int)Math.Clamp(Number(c, "minCount"), 1m, 1000m),
            Role = Optional(c, "role")
        }).ToList();

    public static List<PlanOperation> ReadOperations(JsonElement root)
        => Items(root, "operations").Select(o =>
        {
            var taskId = Optional(o, "taskId");
            var tasks = ReadTasks(o, "tasks");
            var checks = ReadChecks(o);
            var estimate = Number(o, "estimatedUsd");
            return Text(o, "op") switch
            {
                "add_task" => new PlanOperation(PlanOperationKind.AddTask) { Task = tasks.Count > 0 ? tasks[0] : null },
                "split_task" => new PlanOperation(PlanOperationKind.SplitTask, taskId) { Subtasks = tasks },
                "reassign" => new PlanOperation(PlanOperationKind.Reassign, taskId) { Assignee = ReadAssignee(o) },
                "skip_task" => new PlanOperation(PlanOperationKind.SkipTask, taskId) { Reason = Optional(o, "reason") },
                "set_dependencies" => new PlanOperation(PlanOperationKind.SetDependencies, taskId) { DependsOn = Words(o, "dependsOn") },
                _ => new PlanOperation(PlanOperationKind.EditTask, taskId)
                {
                    Title = Optional(o, "title"),
                    Instructions = Optional(o, "instructions"),
                    DoneWhen = checks.Count > 0 ? checks : null,
                    EstimatedUsd = estimate > 0 ? estimate : null
                }
            };
        }).ToList();
}
