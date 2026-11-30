using System.Text;

namespace Lari.AI.Documents;

/// <summary>
/// The document module renders text with LF on every platform. <see cref="StringBuilder.AppendLine()"/> writes the
/// platform line break (CRLF on Windows), which made rendered text, and the chunks cut from it, differ by operating system.
/// </summary>
internal static class LineBreaks
{
    public static StringBuilder AppendLf(this StringBuilder builder) => builder.Append('\n');

    public static StringBuilder AppendLf(this StringBuilder builder, string? value) => builder.Append(value).Append('\n');
}
