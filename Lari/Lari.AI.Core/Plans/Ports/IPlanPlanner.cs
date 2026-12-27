using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Plans.Ports;

/// <summary>A request for a new plan.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="OwnerUserId">The user the plan acts as.</param>
/// <param name="Goal">What to achieve.</param>
public sealed record PlanRequest(string TenantId, string OwnerUserId, string Goal)
{
    /// <summary>A title; the planner writes one when null.</summary>
    public string? Title { get; init; }
    /// <summary>A planner agent instead of the built-in one.</summary>
    public Guid? PlannerAgentId { get; init; }
    /// <summary>The chat session.</summary>
    public string? SessionId { get; init; }
    /// <summary>The agent that asks.</summary>
    public Guid? RequestingAgentId { get; init; }
    /// <summary>The run that asks.</summary>
    public Guid? RequestingRunId { get; init; }
    /// <summary>Limits lower than the tenant's defaults; higher values are cut.</summary>
    public PlanLimits? Limits { get; init; }
    /// <summary>The brand the host pinned the caller to.</summary>
    public string? BrandId { get; init; }
    /// <summary>The permission ceiling of the caller.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }
    /// <summary>How the request arrived.</summary>
    public InputOrigin InputOrigin { get; init; } = InputOrigin.Typed;
}

/// <summary>Creates plans; used by the plan tool and the web API.</summary>
public interface IPlanPlanner
{
    /// <summary>
    /// Writes, validates and stores a plan. It returns a draft with problems, a plan awaiting approval or a running one; it does not wait
    /// for the plan to finish.
    /// </summary>
    ValueTask<WorkPlan> CreatePlanAsync(PlanRequest request, CancellationToken cancellationToken = default);
}
