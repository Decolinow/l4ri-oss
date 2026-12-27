using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>The permissions of a managed API tool or MCP tool nobody chose permissions for.</summary>
internal static class ToolPermissionDefaults
{
    internal static IReadOnlyList<string> ManagedTool { get; } = [LariPermissions.ToolsExecute];
}
