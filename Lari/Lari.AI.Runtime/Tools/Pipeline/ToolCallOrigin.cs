namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>Where a tool call came from. Every origin goes through the same pipeline.</summary>
public enum ToolCallOrigin
{
    /// <summary>The model loop asked for the call.</summary>
    ModelLoop,
    /// <summary>A deterministic plan issued the call.</summary>
    DeterministicPlan,
    /// <summary>The command-line tool bridge relayed the call.</summary>
    CliBridge,
    /// <summary>A hook ran the call.</summary>
    Hook,
    /// <summary>A placeholder resolved to the result of the call.</summary>
    Placeholder,

    /// <summary>The background action executor running a call a person (or the system) cleared earlier. Appended last.</summary>
    BackgroundExecutor
}
