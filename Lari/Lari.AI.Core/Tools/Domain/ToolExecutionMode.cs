namespace Lari.AI.Core.Tools.Domain;

/// <summary>Where a tool call runs relative to the model turn that asked for it. Stored by name and number: only append members.</summary>
public enum ToolExecutionMode
{
    /// <summary>The call runs inside the model turn; an approval pauses the run until it is decided. The default.</summary>
    Inline = 0,

    /// <summary>
    /// The call is recorded as a durable background action and the model gets its id back at once. A tool that needs approval waits
    /// for the decision without pausing the run; one that does not is run by the background executor right away. The result is
    /// never fed back into the run: the model reads it with <c>get_background_action</c>.
    /// </summary>
    Background = 1
}
