using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>One thought signature the API returned and which part of the answer it belongs to.</summary>
/// <param name="Kind"><c>fc</c> (a <c>functionCall</c> part) or <c>text</c> (the last text part, or an empty one).</param>
/// <param name="Index">For <c>fc</c>: the position of the call among the function calls of that answer.</param>
/// <param name="Signature">The opaque value, exactly as received.</param>
internal sealed record GeminiSignature(string Kind, int Index, string Signature)
{
    public const string FunctionCall = "fc";
    public const string Text = "text";
}

/// <summary>
/// Carries the thought signatures of one answer through <see cref="Microsoft.Extensions.AI.TextReasoningContent.ProtectedData"/>,
/// the one place the runtime keeps a provider's opaque reasoning blob and hands it back on the next turn. The runtime
/// concatenates every blob of a streamed answer into one string and re-creates the assistant message, so the value is
/// self-delimiting (one <c>;</c>-terminated segment per envelope) and a signature is addressed by position (the n-th
/// function call, the last text part), never by an object reference. A value of another provider is skipped.
/// </summary>
internal static class GeminiSignatureEnvelope
{
    private const string Prefix = "gemini-signatures:v1:";

    public static string Pack(IReadOnlyList<GeminiSignature> signatures)
    {
        var items = signatures.Select(s => new Dictionary<string, object?> { ["k"] = s.Kind, ["i"] = s.Index, ["s"] = s.Signature });
        return Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(items)) + ";";
    }

    /// <summary>Reads every Gemini segment of <paramref name="value"/>; anything else in the string is ignored.</summary>
    public static IReadOnlyList<GeminiSignature> Unpack(string? value)
    {
        var result = new List<GeminiSignature>();
        if (string.IsNullOrEmpty(value) || !value.Contains(Prefix, StringComparison.Ordinal))
        {
            return result;
        }

        foreach (var segment in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var start = segment.IndexOf(Prefix, StringComparison.Ordinal);
            if (start < 0)
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(Convert.FromBase64String(segment[(start + Prefix.Length)..]));
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var kind = item.TryGetProperty("k", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                    var signature = item.TryGetProperty("s", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    var index = item.TryGetProperty("i", out var i) && i.TryGetInt32(out var parsed) ? parsed : 0;
                    if (kind is GeminiSignature.FunctionCall or GeminiSignature.Text && !string.IsNullOrEmpty(signature))
                    {
                        result.Add(new GeminiSignature(kind, index, signature));
                    }
                }
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                // A damaged envelope costs the signature, never the request.
            }
        }

        return result;
    }

    /// <summary>The value the API documents for history that was not produced by the model (skips the signature check).</summary>
    public const string SkipValidator = "skip_thought_signature_validator";
}
