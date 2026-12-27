using System.Text;

namespace Lari.AI.Runtime.Agents.Files;

/// <summary>Reads the text of an agent file that needs no parser.</summary>
internal static class AgentFileText
{
    private static readonly string[] TextExtensions = [".txt", ".md", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".log"];

    public static bool IsTextual(string? contentType, string fileName)
        => contentType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true
            || contentType is "application/json" or "application/xml"
            || TextExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    public static async Task<string> ReadAsync(Stream stream, int maxCharacters, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var text = new StringBuilder();
        var buffer = new char[8192];
        while (text.Length < maxCharacters)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxCharacters - text.Length)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            text.Append(buffer, 0, read);
        }

        return text.ToString();
    }
}
