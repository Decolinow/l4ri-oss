using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// An opt-in diagnostic for the question "why did this request miss the prompt cache": a line of SHA-256 hashes and lengths of the
/// parts of a request body (tools, system, every message and its blocks, the remaining parameters), never any content. The cache
/// matches a byte prefix (tools, then system, then messages), so two requests that should share a prefix are compared by finding the
/// first index where their hashes differ. Hashes are over the exact bytes of the request body.
/// </summary>
internal static class AnthropicRequestFingerprint
{
    /// <summary>Configuration key (a boolean) that turns the diagnostic on for every Anthropic client the factory creates.</summary>
    public const string ConfigurationKey = "Lari:Diagnostics:AnthropicRequestFingerprints";

    private const int HashLength = 16;

    /// <summary>Builds the one-line fingerprint of a request body, written the way it goes on the wire.</summary>
    public static string Describe(Dictionary<string, object?> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web));
        var root = document.RootElement;
        var line = new StringBuilder();

        line.Append("tools=").Append(Part(root, "tools", out var toolCount)).Append('#').Append(toolCount);
        line.Append(" system=").Append(Part(root, "system", out _));

        var parameters = new StringBuilder();
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "tools" or "system" or "messages") continue;
            parameters.Append(property.Name).Append('=').Append(property.Value.GetRawText()).Append('\n');
        }
        line.Append(" params=").Append(Hash(parameters.ToString())).Append(':').Append(parameters.Length);

        // The chain hash covers tools, system and every message up to the index: the first index where two requests differ in
        // the chain is where their cacheable prefixes stop being the same.
        var chain = Hash(RawOrEmpty(root, "tools") + "\n" + RawOrEmpty(root, "system"));
        line.Append(" messages=[");
        var index = 0;
        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                var raw = message.GetRawText();
                chain = Hash(chain + raw);
                if (index > 0) line.Append(", ");
                var role = message.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : "?";
                line.Append(index).Append(':').Append(role).Append(':').Append(raw.Length).Append(':').Append(Hash(raw))
                    .Append(" chain ").Append(chain).Append(" blocks ").Append(Blocks(message));
                index++;
            }
        }

        return line.Append(']').ToString();
    }

    private static string Part(JsonElement root, string name, out int count)
    {
        count = 0;
        if (!root.TryGetProperty(name, out var element)) return "none";
        if (element.ValueKind == JsonValueKind.Array) count = element.GetArrayLength();
        var raw = element.GetRawText();
        return Hash(raw) + ":" + raw.Length;
    }

    private static string Blocks(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return "-";
        var blocks = new List<string>();
        foreach (var block in content.EnumerateArray())
        {
            var type = block.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : "?";
            var raw = block.GetRawText();
            blocks.Add($"{type}@{raw.Length}@{Hash(raw)[..8]}");
        }

        return "(" + string.Join(" ", blocks) + ")";
    }

    private static string RawOrEmpty(JsonElement root, string name)
        => root.TryGetProperty(name, out var element) ? element.GetRawText() : string.Empty;

    private static string Hash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..HashLength].ToLowerInvariant();
}
