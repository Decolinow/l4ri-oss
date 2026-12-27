using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// Local tenant/user/session workspace layout:
/// <c>root/tenants/{tenant}/users/{user}/sessions/{session}</c>.
/// Uploads received before a run has a session are held in
/// <c>root/uploads/{tenant}/{user}</c> and moved into the session workspace
/// when the run is created.
/// </summary>
public sealed class LocalAgentWorkspaceDirectory : IAgentWorkspaceDirectory
{
    /// <summary>Creates the workspace directory rooted at <paramref name="rootDirectory"/>.</summary>
    public LocalAgentWorkspaceDirectory(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("A workspace root is required.", nameof(rootDirectory));
        }

        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    /// <inheritdoc />
    public string RootDirectory { get; }

    /// <inheritdoc />
    public string GetSessionDirectory(string tenantId, string userId, string? sessionId)
    {
        var path = Path.Combine(
            RootDirectory,
            "tenants",
            HashSegment(tenantId, "default-tenant"),
            "users",
            HashSegment(userId, "anonymous-user"),
            "sessions",
            HashSegment(sessionId, "sessionless"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <inheritdoc />
    public string GetStagingDirectory(string tenantId, string userId)
    {
        var path = Path.Combine(
            RootDirectory,
            "uploads",
            HashSegment(tenantId, "default-tenant"),
            HashSegment(userId, "anonymous-user"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <inheritdoc />
    public string? GetTenantDirectory(string tenantId)
        => Path.Combine(RootDirectory, "tenants", HashSegment(tenantId, "default-tenant"));

    internal static string HashSegment(string? value, string fallback)
    {
        var input = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))
            .ToLowerInvariant();
    }
}
