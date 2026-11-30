namespace Lari.AI.Core.Tools.Domain;

/// <summary>How much harm a tool call can do.</summary>
public enum ToolRisk
{
    /// <summary>Only reads data.</summary>
    ReadOnly,
    /// <summary>Changes data.</summary>
    Write,
    /// <summary>Deletes or irreversibly changes data. Always needs approval.</summary>
    Destructive,
    /// <summary>Acts with elevated rights. Always needs approval.</summary>
    Privileged
}
