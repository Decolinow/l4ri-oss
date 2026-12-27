using System.Text.Json;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Home;

/// <summary>Refuses a high risk call that cannot run before anyone is asked to approve it, and limits how often one asks.</summary>
public sealed class HomeApprovalPreflight(HomePolicy policy, HomeActionGuard guard) : IToolPreflight
{
    /// <inheritdoc />
    public bool AppliesTo(ToolDescriptor tool) => tool?.Name == HomeToolNames.ActHigh;

    /// <inheritdoc />
    public async ValueTask<ToolPreflightResult> CheckAsync(
        ToolDescriptor tool, ToolInvocationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? entityId, action;
        try
        {
            using var document = JsonDocument.Parse(context.Arguments);
            entityId = document.RootElement.GetProperty("entityId").GetString();
            action = document.RootElement.GetProperty("action").GetString();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            entityId = action = null;
        }

        if (string.IsNullOrWhiteSpace(entityId) || string.IsNullOrWhiteSpace(action))
            return ToolPreflightResult.Reject(ToolErrorCodes.InvalidArguments, "entityId and action are required.");

        var (access, refusal, actor) = await policy.CheckAsync(context, entityId, action, cancellationToken).ConfigureAwait(false);
        if (access is not null && access.Risk != HomeRiskClass.High)
            refusal = new("home_wrong_tool", $"This action is {access.Risk} risk. Use {HomeRiskRules.ToolFor(access.Risk)}.");
        if (refusal is null && !context.ApprovalGranted
            && !guard.TryRequestApproval(context.TenantId, actor.UserId ?? string.Empty, $"{context.RunId.Value}/{context.ToolUseId}", access!.Limits))
        {
            refusal = new("home_limit", $"Limit of {access.Limits.ApprovalRequestsPerUserPerHour} approval requests per hour reached.");
        }

        if (refusal is null) return ToolPreflightResult.Valid;
        await policy.AuditAsync(actor, entityId, action, access?.Risk ?? HomeRiskClass.High, HomeAuditResult.Refused,
            entry => entry with { Detail = refusal.Code }).ConfigureAwait(false);
        return ToolPreflightResult.Reject(refusal.Code, refusal.Message);
    }
}
