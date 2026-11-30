using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// The one rule for which directory a tool call works in. The file tools read from it and the output materializer writes into
/// it, so a file the materializer saves is always one the file tools can read.
/// </summary>
internal static class AgentWorkspacePaths
{
    /// <summary>
    /// With a workspace and a call context, the private directory of that tenant, user and session (an empty session has its
    /// own directory); otherwise the fallback directory.
    /// </summary>
    public static string Resolve(IAgentWorkspaceDirectory? workspace, string fallback, ToolInvocationContext? context)
        => workspace is not null && context is not null
            ? workspace.GetSessionDirectory(context.TenantId, context.UserId, context.WorkspaceSessionId ?? context.SessionId)
            : fallback;
}
