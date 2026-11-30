using System.Diagnostics.CodeAnalysis;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// The shell commands a host runs for hooks, keyed by an id that operators choose. Agent data names the id, never
/// the command, so a tenant cannot make the host run arbitrary shell text. The default is empty, which
/// refuses every command hook.
/// </summary>
public sealed class HookCommandAllowlist
{
    /// <summary>An allowlist with no command, which refuses every command hook.</summary>
    public static HookCommandAllowlist Empty { get; } = new(new Dictionary<string, string>());

    private readonly IReadOnlyDictionary<string, string> _commands;

    /// <summary>Creates an allowlist from command id to command text.</summary>
    public HookCommandAllowlist(IReadOnlyDictionary<string, string> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _commands = commands;
    }

    /// <summary>The registered command ids. Command text is never exposed.</summary>
    public IReadOnlyCollection<string> CommandIds => _commands.Keys.ToArray();

    /// <summary>True when <paramref name="commandId"/> is a registered id (ordinal, as in <see cref="TryResolve"/>).</summary>
    public bool Contains(string? commandId) => commandId is not null && _commands.ContainsKey(commandId);

    /// <summary>Looks up the command text of the id.</summary>
    public bool TryResolve(string commandId, [NotNullWhen(true)] out string? command)
    {
        if (commandId is not null && _commands.TryGetValue(commandId, out var found))
        {
            command = found;
            return true;
        }

        command = null;
        return false;
    }
}
