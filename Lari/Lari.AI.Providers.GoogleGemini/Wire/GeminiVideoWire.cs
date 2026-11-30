using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>How an input image conditions the video.</summary>
internal enum GeminiVideoImageRole
{
    /// <summary>The image is the first frame (image to video).</summary>
    FirstFrame,

    /// <summary>The image is a subject reference (for example the persona).</summary>
    Reference
}

internal sealed record GeminiVideoImage(string ContentType, byte[] Content, GeminiVideoImageRole Role);

/// <summary>What one video call asks for, after validation.</summary>
internal sealed record GeminiVideoCall(
    string Prompt,
    IReadOnlyList<GeminiVideoImage> Images,
    string? AspectRatio,
    string Resolution,
    int DurationSeconds,
    bool Background);

/// <summary>The state of an interaction that renders a video.</summary>
internal sealed record GeminiVideoReading(
    GenerationJobState State,
    string? Id,
    string? FailureCode,
    string? FailureMessage,
    string? VideoUri,
    string? InlineBase64,
    GenerationUsage? Usage);

/// <summary>
/// The request body and answer parsing of the Omni video calls (Interactions API). Field names are an assumption until the
/// live check confirms them; answers are read defensively.
/// </summary>
internal static class GeminiVideoWire
{
    public const string CreatePath = "/v1beta/interactions";

    public static byte[] Build(GeminiOptions options, GeminiVideoCall call)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("model", options.VideoModel);
            json.WriteStartArray("input");
            json.WriteStartObject();
            json.WriteString("type", "text");
            json.WriteString("text", call.Prompt);
            json.WriteEndObject();
            foreach (var image in call.Images)
            {
                json.WriteStartObject();
                json.WriteString("type", "image");
                json.WriteString("role", image.Role == GeminiVideoImageRole.FirstFrame ? "first_frame" : "reference");
                json.WriteString("mime_type", image.ContentType);
                json.WriteBase64String("data", image.Content);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("response_modalities");
            json.WriteStringValue("video");
            json.WriteEndArray();
            json.WriteStartObject("generation_config");
            json.WriteStartObject("video_config");
            if (call.AspectRatio is not null)
            {
                json.WriteString("aspect_ratio", call.AspectRatio);
            }

            json.WriteString("resolution", call.Resolution);
            json.WriteNumber("duration_seconds", call.DurationSeconds);
            json.WriteString("delivery", "uri");
            json.WriteEndObject();
            if (!string.IsNullOrWhiteSpace(options.ThinkingLevel)
                && !string.Equals(options.ThinkingLevel, "default", StringComparison.OrdinalIgnoreCase))
            {
                json.WriteString("thinking_level", options.ThinkingLevel);
            }

            json.WriteEndObject();
            json.WriteBoolean("background", call.Background);
            json.WriteBoolean("store", options.StoreInteractions);
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Reads the answer of a create, status or result call. A safety reason turns the reading into a
    /// <see cref="GenerationJobState.Failed"/> with the stable <see cref="GeminiErrorCodes.SafetyBlocked"/> code.
    /// </summary>
    public static GeminiVideoReading Parse(byte[] body)
    {
        using var document = GeminiJson.Parse(body);
        var root = document.RootElement;
        var id = GeminiJson.Str(root, "id", "name");
        var usage = GeminiJson.Usage(root);
        var status = GeminiJson.Str(root, "status")?.Trim().ToLowerInvariant();

        string? uri = null;
        string? inline = null;
        foreach (var output in GeminiJson.Items(root, "outputs"))
        {
            var type = GeminiJson.Str(output, "type");
            var mime = GeminiJson.Str(output, "mime_type", "mimeType");
            if (type is not "video" && mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
            {
                continue;
            }

            uri ??= GeminiJson.Str(output, "uri", "url", "file_uri", "fileUri");
            inline ??= GeminiJson.Str(output, "data");
        }

        var reasons = new[]
        {
            status is "completed" or "in_progress" ? null : status,
            GeminiJson.Str(root, "finish_reason", "finishReason", "block_reason", "blockReason"),
            GeminiJson.Prop(root, "prompt_feedback", "promptFeedback") is { } feedback
                ? GeminiJson.Str(feedback, "block_reason", "blockReason")
                : null,
            GeminiJson.Prop(root, "error") is { ValueKind: JsonValueKind.Object } error
                ? GeminiJson.Str(error, "status", "message", "reason")
                : null
        };
        var blocked = reasons.FirstOrDefault(reason => GeminiSafety.MentionsSafety(reason));
        if (blocked is not null)
        {
            return new GeminiVideoReading(
                GenerationJobState.Failed, id, GeminiErrorCodes.SafetyBlocked,
                $"Gemini refused the request for safety reasons ({GeminiErrorMapper.Bounded(blocked)}).", null, null, usage);
        }

        if (status is "failed" or "cancelled" or "canceled" or "incomplete" or "expired")
        {
            var message = GeminiJson.Prop(root, "error") is { ValueKind: JsonValueKind.Object } failure
                ? GeminiJson.Str(failure, "message") ?? GeminiJson.Str(failure, "status")
                : null;
            return new GeminiVideoReading(
                GenerationJobState.Failed, id, GeminiErrorCodes.GenerationFailed,
                GeminiErrorMapper.Bounded(message) is { Length: > 0 } bounded ? bounded : $"The render ended with status {status}.",
                null, null, usage);
        }

        var finished = status is "completed" or "succeeded" or "done" || (status is null && (uri is not null || inline is not null));
        return new GeminiVideoReading(
            finished ? GenerationJobState.Completed : GenerationJobState.InProgress, id, null, null, uri, inline, usage);
    }
}
