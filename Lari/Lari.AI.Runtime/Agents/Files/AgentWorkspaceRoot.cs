using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// Where the agent workspace root is: <c>Agent:WorkspaceDirectory</c> (absolute, or relative to <c>Agent:WorkingDirectory</c>,
/// which defaults to the current directory), otherwise <c>workspace</c> under the working directory. One rule for everything
/// that lives beside the workspace (the file tools, the ledger outbox).
/// </summary>
public static class AgentWorkspaceRoot
{
    /// <summary>Resolves the workspace root directory from the configuration.</summary>
    public static string Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var workingDirectory = Path.GetFullPath(configuration["Agent:WorkingDirectory"] ?? Directory.GetCurrentDirectory());
        var configured = configuration["Agent:WorkspaceDirectory"];
        return Path.GetFullPath(
            string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(workingDirectory, "workspace")
                : Path.IsPathRooted(configured)
                    ? configured
                    : Path.Combine(workingDirectory, configured));
    }
}
