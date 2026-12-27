using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Application;

namespace Lari.AI.Api.Security;

/// <summary>
/// Writes the security audit entry for a tool approval decision. Both
/// <c>ApprovalsController</c> and <c>AgentRunHub</c> record decisions through this
/// helper so the REST and SignalR transports produce identical entries.
/// </summary>
public static class ToolApprovalAudit
{
    /// <summary>
    /// Records a <see cref="SecurityAuditAction.ToolApprovalGranted"/> or
    /// <see cref="SecurityAuditAction.ToolApprovalRejected"/> entry. A null
    /// <paramref name="audit"/> store is a no-op, matching the optional audit dependency.
    /// </summary>
    public static Task RecordAsync(
        ISecurityAuditStore? audit,
        SecurityAuditAction action,
        string? tenantId,
        string? userId,
        Guid runId,
        string toolCallId,
        CancellationToken cancellationToken = default,
        string? reason = null,
        string? toolName = null,
        ToolRisk? risk = null)
        => ToolDecisionAudit.RecordAsync(audit, action, tenantId, userId, runId, toolCallId, cancellationToken, reason, toolName, risk);

    /// <summary>The tool and the risk of the call a decision is about.</summary>
    public sealed record CallFacts(string? ToolName, ToolRisk? Risk);

    /// <summary>
    /// The tool and the risk of the call the run is paused on, read before the decision is taken (the run keeps its checkpoint until it
    /// resumes). Both are null for a run that is not paused on that call.
    /// </summary>
    public static async ValueTask<CallFacts> DescribeCallAsync(
        IToolRegistry? toolRegistry,
        AgentRun? run,
        string toolCallId,
        CancellationToken cancellationToken)
    {
        var (toolName, risk) = await ToolDecisionAudit.DescribeCallAsync(toolRegistry, run, toolCallId, cancellationToken);
        return new CallFacts(toolName, risk);
    }

    /// <summary>The live risk of a tool; an operation an external CLI agent asked to run has none registered, so it is judged by its kind.</summary>
    public static ValueTask<ToolRisk?> RiskOfAsync(
        IToolRegistry? toolRegistry,
        string toolName,
        bool isCli,
        string tenantId,
        CancellationToken cancellationToken)
        => ToolDecisionAudit.RiskOfAsync(toolRegistry, toolName, isCli, tenantId, cancellationToken);

    private const string ToolMarker = ToolDecisionAudit.ToolMarker;
    private const string RiskMarker = ToolDecisionAudit.RiskMarker;
    private const string ReasonMarker = ToolDecisionAudit.ReasonMarker;

    /// <summary>
    /// The channel a decision arrived through, as the entry records it (for example <c>whatsapp</c>); null for one taken on a screen.
    /// Read only from the part before the reason, which is free text.
    /// </summary>
    public static string? ChannelOf(string? detail)
    {
        if (detail is null) return null;
        var reason = detail.IndexOf(ReasonMarker, StringComparison.Ordinal);
        var head = reason >= 0 ? detail[..reason] : detail;
        const string prefix = ToolDecisionAudit.ViaMarker + "channel:";
        var start = head.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return null;
        var rest = head[(start + prefix.Length)..];
        var end = rest.IndexOf(' ', StringComparison.Ordinal);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>
    /// Reads the run id and the optional reason back from the <c>Detail</c> of an entry written by <see cref="RecordAsync"/>.
    /// False for any other entry (for example a CLI approval, whose id is not a run id of a tool call round).
    /// </summary>
    public static bool TryParseDetail(string? detail, out Guid runId, out string? reason)
        => TryParseDetail(detail, out runId, out reason, out _, out _);

    /// <summary>
    /// Same as the overload without the call facts, and also reads the tool name and the risk the entry records (<c>null</c> when the
    /// entry names none, or when the risk was unknown). The tool and the risk are read only from the part before the reason, which
    /// is free text.
    /// </summary>
    public static bool TryParseDetail(string? detail, out Guid runId, out string? reason, out string? toolName, out ToolRisk? risk)
    {
        runId = Guid.Empty;
        reason = null;
        toolName = null;
        risk = null;
        if (detail is null || !detail.StartsWith("Run ", StringComparison.Ordinal)) return false;
        var colon = detail.IndexOf(':', 4);
        if (colon < 0 || !Guid.TryParseExact(detail.AsSpan(4, colon - 4), "N", out runId)) return false;
        var marker = detail.IndexOf(ReasonMarker, colon, StringComparison.Ordinal);
        if (marker >= 0) reason = detail[(marker + ReasonMarker.Length)..];

        var head = marker >= 0 ? detail[..marker] : detail;
        var via = head.IndexOf(ToolDecisionAudit.ViaMarker, colon, StringComparison.Ordinal);
        if (via >= 0) head = head[..via];
        var toolStart = head.IndexOf(ToolMarker, colon, StringComparison.Ordinal);
        if (toolStart >= 0)
        {
            var nameStart = toolStart + ToolMarker.Length;
            var nameEnd = head.IndexOf(RiskMarker, nameStart, StringComparison.Ordinal);
            if (nameEnd > nameStart)
            {
                toolName = head[nameStart..nameEnd];
                var riskText = head[(nameEnd + RiskMarker.Length)..].TrimEnd('.');
                risk = Enum.TryParse<ToolRisk>(riskText, ignoreCase: false, out var parsed) ? parsed : null;
            }
        }

        return true;
    }
}
