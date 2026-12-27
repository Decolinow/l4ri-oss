using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Synthetic function exposed to the model for one allowed delegation target. Like <see cref="DescriptorAIFunction"/>, invocation is
/// deferred: the model loop recognizes calls by matching the requested
/// function name against <see cref="TargetAgentId"/>'s owning function and
/// runs the child agent itself, rather than letting the framework's default
/// function-invocation machinery call this directly.
/// </summary>
internal sealed class DelegateAIFunction : AIFunction
{
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["task"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "A self-contained assignment: preserve the user's relevant request and named entities, provide known facts and constraints, and specify the expected result. Do not use a generic placeholder such as create_campaign_draft."
            }
        },
        ["required"] = new JsonArray("task"),
        ["additionalProperties"] = false
    });

    public DelegateAIFunction(AgentId targetAgentId, string targetAgentName, string targetAgentDescription)
        : this(targetAgentId, targetAgentName, targetAgentDescription, ToolFunctionName.Normalize("delegate_to_" + targetAgentName))
    {
    }

    /// <summary>Creates the function with a final name already made unique among the functions of one request.</summary>
    internal DelegateAIFunction(AgentId targetAgentId, string targetAgentName, string targetAgentDescription, string functionName)
    {
        TargetAgentId = targetAgentId;
        Name = functionName;
        Description = $"Delegate a self-contained task to the specialist agent '{targetAgentName}': {targetAgentDescription} Include the relevant user request, exact names and URLs, known context, constraints, and expected output. A short label such as create_campaign_draft is not sufficient. The answer is added to this conversation and a long one is cut like any tool output, so say in the task how long it may be and ask only for what you need.";
    }

    internal const string SelfName = "delegate_to_self";
    internal const string ContinueName = "continue_delegation";

    private readonly JsonElement? _schema;

    private DelegateAIFunction(AgentId targetAgentId, string name, string description, JsonObject schema)
    {
        TargetAgentId = targetAgentId;
        Name = name;
        Description = description;
        _schema = JsonSerializer.SerializeToElement(schema);
    }

    /// <summary>The function that hands a task to a copy of the calling agent.</summary>
    internal static DelegateAIFunction ForSelf(AgentId agentId, string agentName, IReadOnlyList<string> models)
    {
        var properties = new JsonObject
        {
            ["task"] = JsonNode.Parse(Schema.GetProperty("properties").GetProperty("task").GetRawText()),
            ["effort"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("low", "medium", "high"),
                ["description"] = "Reasoning effort of the copy. Never more than your own."
            }
        };
        if (models.Count > 0)
        {
            properties["model"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(models.Select(model => (JsonNode?)JsonValue.Create(model)).ToArray()),
                ["description"] = "Model of the copy; leave out to use your own."
            };
        }

        return new DelegateAIFunction(
            agentId,
            SelfName,
            $"Hand a self-contained task to a copy of yourself ('{agentName}', same tools and permissions), for example to read documents, sheets or pages and come back with only the conclusion. The copy does not see this conversation: put in the task everything it needs and say how long the answer may be.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray("task"),
                ["additionalProperties"] = false
            });
    }

    /// <summary>The function that sends a follow-up to a finished child; its target is that child's agent, known per call.</summary>
    internal static DelegateAIFunction ForContinuation(AgentId callingAgentId)
        => new(
            callingAgentId,
            ContinueName,
            "Send a follow-up to an agent you delegated to earlier in this run, after it finished, stopped at a limit or said it lacked data. It keeps its own history, including the tool results it already has, so do not start a new delegation for the same work.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["childRunId"] = new JsonObject { ["type"] = "string", ["description"] = "The childRunId given with that agent's answer." },
                    ["message"] = new JsonObject { ["type"] = "string", ["description"] = "What to do next, with any data it was missing." }
                },
                ["required"] = new JsonArray("childRunId", "message"),
                ["additionalProperties"] = false
            });

    public AgentId TargetAgentId { get; }

    public override string Name { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => _schema ?? Schema;

    protected override ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
        => ValueTask.FromResult<object?>("deferred");
}
