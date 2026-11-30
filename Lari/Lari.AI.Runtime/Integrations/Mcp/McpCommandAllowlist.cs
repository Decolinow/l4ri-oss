namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// The executables a host may start for managed stdio MCP servers. A tenant's MCP record can name only one of
/// these, and the executable is checked after placeholder substitution, so a template cannot change it.
/// Arguments are still tenant data: an allowlisted executable with attacker-chosen arguments is still a risk, so
/// operators should list only executables whose arguments they trust. The default allows nothing.
/// </summary>
public sealed class McpCommandAllowlist
{
    /// <summary>An allowlist with no command, which refuses every stdio command.</summary>
    public static McpCommandAllowlist Empty { get; } = new(Array.Empty<string>());

    private readonly HashSet<string> _commands;

    /// <summary>
    /// Creates an allowlist from the command names; commands are compared exactly (case-sensitive).
    /// </summary>
    public McpCommandAllowlist(IEnumerable<string> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _commands = new HashSet<string>(commands, StringComparer.Ordinal);
    }

    /// <summary>Whether the command is on the list. A blank command is never allowed.</summary>
    public bool IsAllowed(string? command)
        => !string.IsNullOrWhiteSpace(command) && _commands.Contains(command);
}
