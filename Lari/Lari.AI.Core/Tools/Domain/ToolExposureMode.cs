namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// Controls which otherwise-visible tools are included in the model context.
/// Invocation authorization remains mandatory in every mode.
/// </summary>
public enum ToolExposureMode
{
    /// <summary>Preserves the complete tool metadata and defers denial to invocation.</summary>
    Always = 0,

    /// <summary>Includes only tools the requesting user can currently execute.</summary>
    PermittedOnly = 1,

    /// <summary>
    /// Like <see cref="PermittedOnly"/>, and the agent's own module and MCP tools are loaded only when the model finds them with the
    /// provider's tool search. A provider or model without tool search gets the whole list.
    /// </summary>
    Deferred = 2
}
