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

    /// <summary>
    /// Returns the directory that holds every session of the tenant, or <c>null</c> when the layout has none. The tenant quota of
    /// the file tools needs it: with a quota configured and no directory, writes are refused.
    /// </summary>
    string? GetTenantDirectory(string tenantId) => null;
}
