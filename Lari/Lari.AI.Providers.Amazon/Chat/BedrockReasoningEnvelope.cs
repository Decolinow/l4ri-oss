using System.Text.Json;

namespace Lari.AI.Providers.Amazon.Chat;

/// <summary>
/// The opaque <c>TextReasoningContent.ProtectedData</c> of a Bedrock reasoning block. The runtime concatenates the protected
/// data of every reasoning chunk of a turn into one string, so a block is framed (<c>br1.</c> + base64url JSON + <c>;</c>)
/// and a concatenation parses back into the original blocks in order. A block is either a signed reasoning text or a
/// redacted block; both must be returned unchanged when the next turn continues a tool call.
/// </summary>
internal static class BedrockReasoningEnvelope
{
    private const string Prefix = "br1.";

    internal sealed record Block(string? Text, string? Signature, byte[]? Redacted);

    public static string Pack(string? text, string? signature, byte[]? redacted)
    {
        var node = new Dictionary<string, string?>();
        if (redacted is { Length: > 0 })
        {
            node["r"] = Convert.ToBase64String(redacted);
        }
        else
        {
            node["x"] = text ?? string.Empty;
            node["s"] = signature;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(node);
        return Prefix + Convert.ToBase64String(json).Replace('+', '-').Replace('/', '_').TrimEnd('=') + ";";
    }

    /// <summary>The blocks framed in <paramref name="protectedData"/>; empty when it is not framed (a raw signature or another provider's data).</summary>
    public static IReadOnlyList<Block> Unpack(string? protectedData)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return blocks;
        }

        foreach (var segment in protectedData.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!segment.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return [];
            }

            try
            {
                var encoded = segment[Prefix.Length..].Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
                using var document = JsonDocument.Parse(Convert.FromBase64String(encoded));
                var root = document.RootElement;
                if (root.TryGetProperty("r", out var redacted) && redacted.GetString() is { } raw)
                {
                    blocks.Add(new Block(null, null, Convert.FromBase64String(raw)));
                }
                else
                {
                    var text = root.TryGetProperty("x", out var x) ? x.GetString() : string.Empty;
                    var signature = root.TryGetProperty("s", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    blocks.Add(new Block(text ?? string.Empty, signature, null));
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return [];
            }
        }

        return blocks;
    }
}
