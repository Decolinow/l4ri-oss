namespace Lari.AI.Runtime.Tools.Infrastructure.InMemory;

/// <summary>How <see cref="InMemoryToolRegistry"/> decides which public methods of a registered type become tools.</summary>
public enum ToolDiscoveryMode
{
    /// <summary>Only methods marked with <c>[LariTool]</c> or <c>[ToolName]</c> become tools.</summary>
    OptIn,

    /// <summary>Every public declared method becomes a tool. Kept so a host can migrate; see <see cref="InMemoryToolRegistry.LegacyRegistrations"/>.</summary>
    Legacy
}
