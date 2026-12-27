using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>Writes the security audit entry of a tool approval decision, the same for every way a decision arrives.</summary>
public static class ToolDecisionAudit
{
    /// <summary>Precedes the tool name in the detail.</summary>
    public const string ToolMarker = " Tool: ";
    /// <summary>Precedes the risk.</summary>
    public const string RiskMarker = " Risk: ";
    /// <summary>Precedes how a decision that did not come from the console arrived.</summary>
    public const string ViaMarker = " Via: ";
    /// <summary>Precedes the reason, which is free text and always last.</summary>
    public const string ReasonMarker = " Reason: ";

    private const int MaxReasonLength = 500;
    private const int MaxToolCallIdLength = 128;
    private const int MaxViaLength = 400;

    /// <summary>Records a granted or rejected approval; does nothing without a store.</summary>
    public static async Task RecordAsync(
        ISecurityAuditStore? audit,
        SecurityAuditAction action,
        string? tenantId,
        string? userId,
        Guid runId,
        string toolCallId,
        CancellationToken cancellationToken = default,
        string? reason = null,
        string? toolName = null,
        ToolRisk? risk = null,
        string? via = null)
    {
        if (action is not (SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Only tool approval decisions are recorded by ToolApprovalAudit.");
        }

        if (audit is null)
        {
            return;
        }

        var verb = action == SecurityAuditAction.ToolApprovalGranted ? "approved" : "rejected";
        await audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                tenantId ?? string.Empty,
                userId,
                toolCallId,
                action,
                $"Run {runId:N}: tool call {SafeId(toolCallId)} {verb}.{ToolSuffix(toolName, risk)}{ViaSuffix(via)}{ReasonSuffix(reason)}",
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

    /// <summary>The tool and risk of the call the run is paused on; both null when it is paused on another call.</summary>
    public static async ValueTask<(string? ToolName, ToolRisk? Risk)> DescribeCallAsync(
        IToolRegistry? toolRegistry, AgentRun? run, string toolCallId, CancellationToken cancellationToken)
    {
        var checkpoint = run?.ToolCallCheckpoint;
        var toolName = checkpoint?.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        if (run is null || checkpoint is null || string.IsNullOrEmpty(toolName))
        {
            return (null, null);
        }

        return (toolName, await RiskOfAsync(toolRegistry, toolName, checkpoint.CliApprovalId is not null, run.TenantId, cancellationToken));
    }

    /// <summary>The live risk of a tool; an operation of an external CLI agent has none registered, so it is judged by its kind.</summary>
    public static async ValueTask<ToolRisk?> RiskOfAsync(
        IToolRegistry? toolRegistry, string toolName, bool isCli, string tenantId, CancellationToken cancellationToken)
    {
        if (isCli)
        {
            return toolName.EndsWith("run_command", StringComparison.Ordinal) ? ToolRisk.Destructive : ToolRisk.Write;
        }

        if (toolRegistry is null || string.IsNullOrEmpty(toolName))
        {
            return null;
        }

        return (await toolRegistry.GetDescriptorAsync(toolName, tenantId, cancellationToken))?.Risk;
    }

    /// <summary>
    /// An id that comes from the model or a channel: control characters dropped, whitespace replaced and length capped, so it
    /// can neither forge a marker of the detail nor spread over lines.
    /// </summary>
    public static string SafeId(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(Math.Min(id.Length, MaxToolCallIdLength));
        foreach (var character in id)
        {
            if (builder.Length >= MaxToolCallIdLength)
            {
                break;
            }

            if (char.IsControl(character))
            {
                continue;
            }

            builder.Append(char.IsWhiteSpace(character) ? '_' : character);
        }

        return builder.ToString();
    }

    private static string ToolSuffix(string? toolName, ToolRisk? risk)
    {
        var name = SafeId(toolName);
        return name.Length == 0 ? string.Empty : $"{ToolMarker}{name}{RiskMarker}{risk?.ToString() ?? "Unknown"}.";
    }

    private static string ViaSuffix(string? via)
    {
        var text = via?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return ViaMarker + (text.Length <= MaxViaLength ? text : text[..MaxViaLength]);
    }

    private static string ReasonSuffix(string? reason)
    {
        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text)) return string.Empty;
        text = text.ReplaceLineEndings(" ");
        return ReasonMarker + (text.Length <= MaxReasonLength ? text : text[..MaxReasonLength]);
    }
}
