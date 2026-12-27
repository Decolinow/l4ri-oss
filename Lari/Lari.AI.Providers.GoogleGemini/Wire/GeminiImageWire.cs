using System.Text;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>One inline image of a request.</summary>
internal sealed record GeminiInlineImage(string ContentType, byte[] Content);

/// <summary>What one image call asks for, after validation.</summary>
internal sealed record GeminiImageCall(
    string Prompt,
    IReadOnlyList<GeminiInlineImage> Images,
    string? AspectRatio,
    string ImageSize);

/// <summary>The first image of an answer.</summary>
internal sealed record GeminiImageOutput(byte[] Content, string ContentType, string? RequestId, GenerationUsage? Usage);

/// <summary>
/// The request bodies and answer parsing of the image calls. The two surfaces (Interactions and <c>generateContent</c>)
/// are kept side by side so a live check can switch between them with one module parameter. The Interactions field
/// names are an assumption until a live check confirms them; every reading of an answer is defensive.
/// </summary>
internal static class GeminiImageWire
{
    public static byte[] Build(GeminiOptions options, GeminiImageCall call)
        => options.ImageApi == GeminiImageApi.Interactions ? BuildInteractions(options, call) : BuildGenerateContent(options, call);

    public static string Path(GeminiOptions options)
        => options.ImageApi == GeminiImageApi.Interactions
            ? "/v1beta/interactions"
            : $"/v1beta/models/{options.ImageModel}:generateContent";

    private static byte[] BuildInteractions(GeminiOptions options, GeminiImageCall call)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("model", options.ImageModel);
            json.WriteStartArray("input");
            json.WriteStartObject();
            json.WriteString("type", "text");
            json.WriteString("text", call.Prompt);
            json.WriteEndObject();
            foreach (var image in call.Images)
            {
                json.WriteStartObject();
                json.WriteString("type", "image");
                json.WriteString("mime_type", image.ContentType);
                json.WriteBase64String("data", image.Content);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("response_modalities");
            json.WriteStringValue("image");
            json.WriteEndArray();
            json.WriteStartObject("generation_config");
            json.WriteStartObject("image_config");
            if (call.AspectRatio is not null)
            {
                json.WriteString("aspect_ratio", call.AspectRatio);
            }

            json.WriteString("image_size", call.ImageSize);
            json.WriteEndObject();
            if (SendsThinking(options))
            {
                json.WriteString("thinking_level", ThinkingLevel(options));
            }

            json.WriteEndObject();
            json.WriteBoolean("store", options.StoreInteractions);
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static byte[] BuildGenerateContent(GeminiOptions options, GeminiImageCall call)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteStartArray("contents");
            json.WriteStartObject();
            json.WriteString("role", "user");
            json.WriteStartArray("parts");
            json.WriteStartObject();
            json.WriteString("text", call.Prompt);
            json.WriteEndObject();
            foreach (var image in call.Images)
            {
                json.WriteStartObject();
                json.WriteStartObject("inline_data");
                json.WriteString("mime_type", image.ContentType);
                json.WriteBase64String("data", image.Content);
                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("generationConfig");
            json.WriteStartArray("responseModalities");
            json.WriteStringValue("IMAGE");
            json.WriteEndArray();
            json.WriteStartObject("imageConfig");
            if (call.AspectRatio is not null)
            {
                json.WriteString("aspectRatio", call.AspectRatio);
            }

            json.WriteString("imageSize", call.ImageSize);
            json.WriteEndObject();
            if (SendsThinking(options))
            {
                json.WriteStartObject("thinkingConfig");
                json.WriteString("thinkingLevel", ThinkingLevel(options));
                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static bool SendsThinking(GeminiOptions options)
        => !string.Equals(options.ThinkingLevel, "default", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(options.ThinkingLevel);

    private static string ThinkingLevel(GeminiOptions options)
    {
        // The live Gemini Pro Image endpoint accepts only low and high, despite the shared image module exposing
        // the broader set used by other Gemini image models. Keep the configured default affordable and valid.
        if (string.Equals(options.ImageModel, "gemini-3-pro-image", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(options.ThinkingLevel, "minimal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(options.ThinkingLevel, "medium", StringComparison.OrdinalIgnoreCase)))
        {
            return "low";
        }

        return options.ThinkingLevel;
    }

    /// <summary>
    /// Reads the answer of an image call and returns its first image. A thought image (an intermediate the model drew while
    /// reasoning) is never returned. A safety refusal, whether it comes as a prompt block, a finish reason or a failed
    /// status, is raised as the permanent <see cref="GeminiErrorCodes.SafetyBlocked"/> failure.
    /// </summary>
    public static GeminiImageOutput Parse(GeminiOptions options, byte[] body)
    {
        using var document = GeminiJson.Parse(body);
        var root = document.RootElement;
        var requestId = GeminiJson.Str(root, "id", "responseId", "response_id", "name");
        var usage = GeminiJson.Usage(root);

        ThrowIfBlocked(root);

        var text = new StringBuilder();
        foreach (var part in Parts(root, options.ImageApi))
        {
            if (GeminiJson.Prop(part, "thought") is { ValueKind: JsonValueKind.True })
            {
                continue;
            }

            if (GeminiJson.Str(part, "text") is { } words)
            {
                text.Append(words);
            }

            var data = GeminiJson.Str(part, "data");
            var inline = GeminiJson.Prop(part, "inline_data", "inlineData");
            if (data is null && inline is { } holder)
            {
                data = GeminiJson.Str(holder, "data");
            }

            var type = GeminiJson.Str(part, "type");
            var declared = GeminiJson.Str(part, "mime_type", "mimeType") ?? (inline is { } h ? GeminiJson.Str(h, "mime_type", "mimeType") : null);
            var isImage = type is "image" || declared?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
            if (data is null || !isImage)
            {
                continue;
            }

            var (content, contentType) = Decode(data, options.MaxResponseBytes);
            return new GeminiImageOutput(content, contentType, requestId, usage);
        }

        var reason = FinishReason(root);
        var detail = text.Length > 0 ? $" It answered with text: {GeminiErrorMapper.Bounded(text.ToString())}" : string.Empty;
        throw new GeminiException(
            GeminiErrorCategory.NoOutput,
            $"Gemini returned no image{(reason is null ? string.Empty : $" (finish reason {reason})")}.{detail}");
    }

    private static IEnumerable<JsonElement> Parts(JsonElement root, GeminiImageApi api)
    {
        if (api == GeminiImageApi.Interactions)
        {
            foreach (var output in GeminiJson.Items(root, "outputs"))
            {
                yield return output;
            }

            foreach (var step in GeminiJson.Items(root, "steps"))
            {
                if (GeminiJson.Str(step, "type") is not { } type
                    || !(string.Equals(type, "model_output", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, "modelOutput", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (var content in GeminiJson.Items(step, "content"))
                {
                    yield return content;
                }
            }

            yield break;
        }

        foreach (var candidate in GeminiJson.Items(root, "candidates").Take(1))
        {
            if (GeminiJson.Prop(candidate, "content") is { } content)
            {
                foreach (var part in GeminiJson.Items(content, "parts"))
                {
                    yield return part;
                }
            }
        }
    }

    private static string? FinishReason(JsonElement root)
    {
        if (GeminiJson.Str(root, "finish_reason", "finishReason", "status") is { } direct)
        {
            return direct;
        }

        foreach (var candidate in GeminiJson.Items(root, "candidates").Take(1))
        {
            if (GeminiJson.Str(candidate, "finishReason", "finish_reason") is { } reason)
            {
                return reason;
            }
        }

        return null;
    }

    private static void ThrowIfBlocked(JsonElement root)
    {
        var reasons = new List<string?>
        {
            GeminiJson.Str(root, "finish_reason", "finishReason", "block_reason", "blockReason"),
            GeminiJson.Prop(root, "prompt_feedback", "promptFeedback") is { } feedback
                ? GeminiJson.Str(feedback, "block_reason", "blockReason")
                : null
        };
        if (GeminiJson.Prop(root, "error") is { ValueKind: JsonValueKind.Object } error)
        {
            reasons.Add(GeminiJson.Str(error, "status", "message", "reason"));
        }

        foreach (var candidate in GeminiJson.Items(root, "candidates").Take(1))
        {
            reasons.Add(GeminiJson.Str(candidate, "finishReason", "finish_reason"));
        }

        var status = GeminiJson.Str(root, "status");
        if (status is not null && !string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            && GeminiSafety.MentionsSafety(status))
        {
            reasons.Add(status);
        }

        var blocked = reasons.FirstOrDefault(reason => GeminiSafety.MentionsSafety(reason));
        if (blocked is not null)
        {
            throw new GeminiException(
                GeminiErrorCategory.SafetyBlocked,
                $"Gemini refused the request for safety reasons ({GeminiErrorMapper.Bounded(blocked)}). The prompt and the references were not changed and the call is not retried.");
        }

        var statusText = GeminiJson.Str(root, "status");
        if (statusText is not null && statusText.ToLowerInvariant() is "failed" or "cancelled" or "canceled")
        {
            throw new GeminiException(GeminiErrorCategory.GenerationFailed, $"The Gemini call ended with status {GeminiErrorMapper.Bounded(statusText)}.");
        }
    }

    private static (byte[] Content, string ContentType) Decode(string base64, long maxBytes)
    {
        if (base64.Length / 4 * 3 > maxBytes)
        {
            throw new GeminiException(GeminiErrorCategory.ResponseTooLarge, $"The generated image is larger than the {maxBytes} byte cap.");
        }

        byte[] content;
        try
        {
            content = Convert.FromBase64String(base64);
        }
        catch (FormatException exception)
        {
            throw new GeminiException(
                GeminiErrorCategory.InvalidResponse, "The generated image is not valid base64.", innerException: exception);
        }

        var contentType = Sniff(content)
            ?? throw new GeminiException(GeminiErrorCategory.InvalidResponse, "Gemini returned image data that is not a PNG, JPEG or WebP file.");
        return (content, contentType);
    }

    /// <summary>The media type of an image by its signature, or null.</summary>
    public static string? Sniff(byte[] b)
    {
        if (b.Length < 12)
        {
            return null;
        }

        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        {
            return "image/png";
        }

        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
        {
            return "image/jpeg";
        }

        return b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P'
                ? "image/webp"
                : null;
    }
}
