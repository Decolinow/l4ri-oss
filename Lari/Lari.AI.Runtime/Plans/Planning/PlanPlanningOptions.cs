using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>Settings of the planner, the replanner and the reviewer of plans.</summary>
public sealed class PlanPlanningOptions
{
    /// <summary>The id of the built-in planner, stored on plans that name no other.</summary>
    public static readonly Guid BuiltInPlannerAgentId = new("0f1a7b52-6c3d-4f8e-9a21-706c616e6e72");

    /// <summary>
    /// The chat client of the planner and the reviewer; set it to the one of the default agent. <c>null</c> asks the provider the
    /// automatic default agent would use, then the host's unnamed client.
    /// </summary>
    public string? ChatClientName { get; set; }
    /// <summary>
    /// The model of the default agent. Used instead of the built-in planner model when the client is not Anthropic, which is the
    /// only one that knows it.
    /// </summary>
    public string? ModelId { get; set; }
    /// <summary>Times the planner may correct a plan that does not validate.</summary>
    public int MaxCorrections { get; set; } = 2;
    /// <summary>Most output tokens of one planner call.</summary>
    public int MaxOutputTokens { get; set; } = 16_000;

    /// <summary>The built-in planner as an agent, with the model of a plan.</summary>
    internal static AgentDefinition BuiltInAgent(string tenantId, string modelId, string? chatClientName) => new()
    {
        Id = new AgentId(BuiltInPlannerAgentId),
        VersionId = new AgentVersionId(BuiltInPlannerAgentId),
        Name = "Planner",
        Description = "Plans long tasks and checks their results.",
        TenantId = tenantId,
        ChatClientName = chatClientName ?? string.Empty,
        ModelId = modelId
    };
}
