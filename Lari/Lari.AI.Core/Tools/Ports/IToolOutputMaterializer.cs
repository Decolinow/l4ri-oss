using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>Keeps long tool output out of the model context by saving it to a file.</summary>
public interface IToolOutputMaterializer
{
    /// <summary>
    /// Returns <paramref name="output"/> unchanged when it has at most <paramref name="maxInlineCharacters"/> characters; otherwise returns a short text that points to where the full output was saved.
    /// </summary>
    ValueTask<string> MaterializeAsync(
        ToolInvocationContext context,
        string? output,
        int maxInlineCharacters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as the overload without a line limit, with the number of lines kept inline chosen by the caller (a tool may set its
    /// own). The default implementation ignores the line limit, so an implementation written before this member keeps compiling.
    /// </summary>
    ValueTask<string> MaterializeAsync(
        ToolInvocationContext context,
        string? output,
        int maxInlineCharacters,
        int maxInlineLines,
        CancellationToken cancellationToken = default)
        => MaterializeAsync(context, output, maxInlineCharacters, cancellationToken);
}
