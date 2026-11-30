namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// Resolves the private filesystem roots used by an agent run. The model only
/// receives paths relative to the session root; tenant, user and session
/// identifiers are hashed before becoming directory names.
/// </summary>
public interface IAgentWorkspaceDirectory
{
    /// <summary>The root directory of the workspace.</summary>
    string RootDirectory { get; }

    /// <summary>Returns the directory of the session of the user in the tenant.</summary>
    string GetSessionDirectory(string tenantId, string userId, string? sessionId);

    /// <summary>Returns the staging directory of the user in the tenant.</summary>
    string GetStagingDirectory(string tenantId, string userId);
}
