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
        Description = $"Delegate a self-contained task to the specialist agent '{targetAgentName}': {targetAgentDescription} Include the relevant user request, exact names and URLs, known context, constraints, and expected output. A short label such as create_campaign_draft is not sufficient.";
    }

    public AgentId TargetAgentId { get; }

    public override string Name { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => Schema;

    protected override ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
        => ValueTask.FromResult<object?>("deferred");
}
