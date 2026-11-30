namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>Where the value of a placeholder comes from.</summary>
public enum PlaceholderSourceKind
{
    /// <summary>A fixed text stored with the definition.</summary>
    Fixed,
    /// <summary>An environment variable of the host.</summary>
    EnvironmentVariable,
    /// <summary>The result of calling a tool.</summary>
    ToolResult
}
