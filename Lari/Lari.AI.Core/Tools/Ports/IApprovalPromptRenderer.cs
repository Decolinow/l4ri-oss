using System.Globalization;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// Shows a pending call of one tool as plain text, so it can be approved by a reply on a channel. A tool without a renderer is
/// approved in the console only.
/// </summary>
public interface IApprovalPromptRenderer
{
    /// <summary>The tool it renders.</summary>
    string ToolName { get; }

    /// <summary>
    /// Text that shows everything an approval would do. Null when it cannot show all of it; the call is then approved in the
    /// console only.
    /// </summary>
    string? Render(string argumentsJson, CultureInfo culture);

    /// <summary>
    /// The same text with the instants it shows in <paramref name="timeZone"/>, the time zone of the person who reads it.
    /// A renderer without instants needs no implementation of its own.
    /// </summary>
    string? Render(string argumentsJson, CultureInfo culture, TimeZoneInfo timeZone) => Render(argumentsJson, culture);
}
