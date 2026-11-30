using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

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
        ToolRisk? risk = null)
    {
        if (action is not (SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected))
        {
            throw new ArgumentOutOfRangeException(
                nameof(action),
                action,
                "Only tool approval decisions are recorded by ToolApprovalAudit.");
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
                $"Run {runId:N}: tool call {SafeId(toolCallId)} {verb}.{ToolSuffix(toolName, risk)}{ReasonSuffix(reason)}",
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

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
        var checkpoint = run?.ToolCallCheckpoint;
        var toolName = checkpoint?.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        if (run is null || checkpoint is null || string.IsNullOrEmpty(toolName))
        {
            return new CallFacts(null, null);
        }

        return new CallFacts(
            toolName,
            await RiskOfAsync(toolRegistry, toolName, checkpoint.CliApprovalId is not null, run.TenantId, cancellationToken));
    }

    /// <summary>The live risk of a tool; an operation an external CLI agent asked to run has none registered, so it is judged by its kind.</summary>
    public static async ValueTask<ToolRisk?> RiskOfAsync(
        IToolRegistry? toolRegistry,
        string toolName,
        bool isCli,
        string tenantId,
        CancellationToken cancellationToken)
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

    private const string ToolMarker = " Tool: ";
    private const string RiskMarker = " Risk: ";
    private const string UnknownRisk = "Unknown";

    /// <summary>
    /// <c> Tool: name Risk: Write.</c> The name goes through <see cref="SafeId"/> (it has no whitespace, so the markers cannot be forged);
    /// an unknown risk is written as <c>Unknown</c>. Nothing is written when the tool is not known.
    /// </summary>
    private static string ToolSuffix(string? toolName, ToolRisk? risk)
    {
        var name = SafeId(toolName);
        return name.Length == 0 ? string.Empty : $"{ToolMarker}{name}{RiskMarker}{risk?.ToString() ?? UnknownRisk}.";
    }

    private const string ReasonMarker = " Reason: ";
    private const int MaxReasonLength = 500;
    private const int MaxToolCallIdLength = 128;

    /// <summary>
    /// The tool call id comes from the model, so it goes into the detail only after control characters are dropped, whitespace (which
    /// the reason marker needs) is replaced and the length is capped. A forged id can then never contain the marker that
    /// <see cref="TryParseDetail(string?, out Guid, out string?)"/> reads the reason after, nor spread over several lines.
    /// </summary>
    internal static string SafeId(string? toolCallId)
    {
        if (string.IsNullOrEmpty(toolCallId))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(Math.Min(toolCallId.Length, MaxToolCallIdLength));
        foreach (var character in toolCallId)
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

    private static string ReasonSuffix(string? reason)
    {
        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text)) return string.Empty;
        text = text.ReplaceLineEndings(" ");
        return ReasonMarker + (text.Length <= MaxReasonLength ? text : text[..MaxReasonLength]);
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
