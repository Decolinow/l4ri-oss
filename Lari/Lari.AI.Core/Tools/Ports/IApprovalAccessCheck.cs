using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// A host rule about whose data an approval reaches, such as the brand of the action. Asked on the server before every approval,
/// whatever it arrived by, and before a list, detail or count shows another person's call to a reader; a rejection never asks. Every
/// registered check must agree, and one that throws refuses.
/// </summary>
public interface IApprovalAccessCheck
{
    /// <summary>
    /// Whether the person of <see cref="ApprovalPreviewRequest.Context"/> (the approver) may approve this call of
    /// <see cref="ApprovalPreviewRequest.RequestedBy"/>. The context carries the scope the run was pinned to and the arguments.
    /// </summary>
    ValueTask<bool> MayApproveAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken);
}

/// <summary>Asks the registered <see cref="IApprovalAccessCheck"/>s about an approval.</summary>
public static class ApprovalAccess
{
    /// <summary>What a refused approver is told.</summary>
    public const string Refused = "You do not have access to what this action belongs to, so you cannot approve it.";

    /// <summary>
    /// The tool name of a request that asks whether a person may read another person's run or work plan, which is no call of a tool.
    /// The context carries only the scope it was pinned to; a check that restricts by scope refuses one that has none.
    /// </summary>
    public const string WorkReading = "lari.work.read";

    /// <summary>
    /// The arguments of a <see cref="WorkReading"/> request about work whose tool calls cannot be told, such as a run whose history is
    /// gone. A check that restricts by what the calls reached refuses it to whoever does not reach everything.
    /// </summary>
    public const string UnknownHistory = """{"history":"unknown"}""";

    /// <summary>
    /// Whether <paramref name="reader"/> may read the work of <paramref name="owner"/> pinned to <paramref name="brandId"/>: a run,
    /// a delegated run or a work plan. Their own work is always theirs to read.
    /// </summary>
    public static ValueTask<bool> MayReadWorkAsync(
        IEnumerable<IApprovalAccessCheck>? checks, string tenantId, string? reader, string? owner, string? brandId,
        IReadOnlyList<string>? permissionCeiling, CancellationToken cancellationToken)
        => !string.IsNullOrWhiteSpace(reader) && string.Equals(reader, owner, StringComparison.Ordinal)
            ? ValueTask.FromResult(true)
            : AskReadingAsync(checks, tenantId, reader, owner, brandId, "{}", permissionCeiling, cancellationToken);

    /// <summary>
    /// Whether <paramref name="reader"/> may read the work of <paramref name="owner"/> whose tool calls cannot be told. With no owner and
    /// no brand it asks whether the reader reaches everything, which a total over every scope needs.
    /// </summary>
    public static ValueTask<bool> MayReadUnknownWorkAsync(
        IEnumerable<IApprovalAccessCheck>? checks, string tenantId, string? reader, string? owner, string? brandId,
        IReadOnlyList<string>? permissionCeiling, CancellationToken cancellationToken)
        => AskReadingAsync(checks, tenantId, reader, owner, brandId, UnknownHistory, permissionCeiling, cancellationToken);

    private static ValueTask<bool> AskReadingAsync(
        IEnumerable<IApprovalAccessCheck>? checks, string tenantId, string? reader, string? owner, string? brandId, string arguments,
        IReadOnlyList<string>? permissionCeiling, CancellationToken cancellationToken)
        => MayApproveAsync(checks, new ApprovalPreviewRequest(
            new ToolInvocationContext(string.Empty, WorkReading, arguments, new AgentRunId(Guid.Empty), tenantId)
            {
                UserId = reader ?? string.Empty,
                BrandId = brandId,
                PermissionCeiling = permissionCeiling
            }, owner ?? string.Empty), cancellationToken);

    /// <summary>
    /// True when no check is registered or all agree. Without a request (its run could not be read), without an approver, or when
    /// a check fails, the answer is no.
    /// </summary>
    public static async ValueTask<bool> MayApproveAsync(
        IEnumerable<IApprovalAccessCheck>? checks, ApprovalPreviewRequest? request, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var check in checks ?? [])
            {
                if (request is null || string.IsNullOrWhiteSpace(request.Context.UserId)
                    || !await check.MayApproveAsync(request, cancellationToken).ConfigureAwait(false)) return false;
            }

            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// The same for the call <paramref name="toolCallId"/> a run is paused on. A run that cannot be read is refused; a pause that
    /// names no tool call (a CLI operation) is checked by the scope of the run alone.
    /// </summary>
    public static ValueTask<bool> MayApproveAsync(
        IEnumerable<IApprovalAccessCheck>? checks, AgentRun? run, string toolCallId, string? approver,
        IReadOnlyList<string>? permissionCeiling, CancellationToken cancellationToken)
    {
        if (checks?.Any() != true) return ValueTask.FromResult(true);
        if (run is null) return ValueTask.FromResult(false);
        var call = run.ToolCallCheckpoint?.Calls.FirstOrDefault(c => string.Equals(c.CallId, toolCallId, StringComparison.Ordinal));
        return MayApproveAsync(checks, new ApprovalPreviewRequest(
            new ToolInvocationContext(toolCallId, call?.ToolName ?? string.Empty, call?.ArgumentsJson ?? "{}", run.Id, run.TenantId)
            {
                UserId = approver ?? string.Empty,
                BrandId = run.BrandId ?? run.ToolCallCheckpoint?.BrandId,
                PermissionCeiling = permissionCeiling
            }, run.UserId), cancellationToken);
    }
}
