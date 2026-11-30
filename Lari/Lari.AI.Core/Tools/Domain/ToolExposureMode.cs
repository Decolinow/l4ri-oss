namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// Controls which otherwise-visible tools are included in the model context.
/// Invocation authorization remains mandatory in both modes.
/// </summary>
public enum ToolExposureMode
{
    /// <summary>Preserves the complete tool metadata and defers denial to invocation.</summary>
    Always = 0,

    /// <summary>Includes only tools the requesting user can currently execute.</summary>
    PermittedOnly = 1
}
