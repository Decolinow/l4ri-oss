using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>What one speech call asks for, after validation. <c>Style</c> is the optional delivery description.</summary>
internal sealed record GeminiSpeechCall(string Model, string Voice, string Text, string? Style);

/// <summary>Audio of an answer: 16-bit signed little-endian mono PCM plus its sample rate, with the answer's id and usage.</summary>
internal sealed record GeminiSpeechOutput(byte[] Pcm, int SampleRate, string? RequestId, GenerationUsage? Usage);

/// <summary>
/// The request body and answer parsing of text to speech. IMPLEMENTED SURFACE: the Interactions API,
/// <c>POST /v1beta/interactions</c>, exactly as the official speech page documents it
/// (https://aistudio.google.com/docs/speech-generation, where https://ai.google.dev/gemini-api/docs/speech-generation redirects,
/// read 2026-12-02). That page documents only the Interactions API; it gives no <c>generateContent</c> + <c>speechConfig</c>
/// example, so <c>generateContent</c> is NOT implemented and no field of it is guessed.
/// <para>
/// Documented fields used: <c>model</c>; <c>input[]</c> of <c>{type:"user_input", content:[{type:"text", text, annotations:[{type:"speech_metadata", style}]}]}</c>;
/// <c>response_format {type:"audio", mime_type:"audio/l16", sample_rate}</c>; <c>generation_config.speech_config</c> as an array
/// <c>[{voice}]</c> for one speaker. Answer: <c>steps[]</c>, the <c>model_output</c> step, its <c>content[]</c> entry of type
/// <c>audio</c>, field <c>data</c> (base64). <c>store</c> (default true at the service) is documented on the Interactions overview page;
/// it is always sent so nothing is kept unless the host and tenant allowed <c>StoreInteractions</c>. The pinned <c>Api-Revision</c>
/// header of the image calls is NOT sent: the speech page documents none, and the image client reads an <c>outputs</c> answer shape
/// that differs from the documented <c>steps</c> shape. The language is detected from the text by the service; the page documents no language field.
/// </para>
/// </summary>
internal static class GeminiSpeechWire
{
    public const string Path = "/v1beta/interactions";
    public const int SampleRate = 24_000;
    public const string PcmMimeType = "audio/l16";

    public static byte[] Build(GeminiOptions options, GeminiSpeechCall call)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("model", call.Model);
            json.WriteStartArray("input");
            json.WriteStartObject();
            json.WriteString("type", "user_input");
            json.WriteStartArray("content");
            json.WriteStartObject();
            json.WriteString("type", "text");
            json.WriteString("text", call.Text);
            if (!string.IsNullOrWhiteSpace(call.Style))
            {
                json.WriteStartArray("annotations");
                json.WriteStartObject();
                json.WriteString("type", "speech_metadata");
                json.WriteString("style", call.Style);
                json.WriteEndObject();
                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("response_format");
            json.WriteString("type", "audio");
            json.WriteString("mime_type", PcmMimeType);
            json.WriteNumber("sample_rate", SampleRate);
            json.WriteEndObject();
            json.WriteStartObject("generation_config");
            json.WriteStartArray("speech_config");
            json.WriteStartObject();
            json.WriteString("voice", call.Voice);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteBoolean("store", options.StoreInteractions);
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>Reads the audio of an answer. A safety refusal is the permanent <see cref="GeminiErrorCodes.SafetyBlocked"/> failure.</summary>
    public static GeminiSpeechOutput Parse(GeminiOptions options, byte[] body)
    {
        using var document = GeminiJson.Parse(body);
        var root = document.RootElement;
        var requestId = GeminiJson.Str(root, "id", "response_id", "responseId", "name");
        var usage = GeminiJson.Usage(root);
        ThrowIfFailed(root);

        string? data = null;
        string? mime = null;
        foreach (var entry in AudioEntries(root))
        {
            // The documented read takes the last audio entry.
            data = GeminiJson.Str(entry, "data");
            mime = GeminiJson.Str(entry, "mime_type", "mimeType");
        }

        if (data is null)
        {
            throw new GeminiException(GeminiErrorCategory.NoOutput, "Gemini returned no audio.");
        }

        if (data.Length / 4 * 3 > options.MaxResponseBytes)
        {
            throw new GeminiException(GeminiErrorCategory.ResponseTooLarge, $"The generated audio is larger than the {options.MaxResponseBytes} byte cap.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(data);
        }
        catch (FormatException exception)
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "The generated audio is not valid base64.", innerException: exception);
        }

        var (pcm, rate) = IsWav(bytes) ? FromWav(bytes) : (bytes, RateOf(mime));
        if (pcm.Length == 0 || pcm.Length % 2 != 0)
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "The generated audio is empty or is not 16-bit PCM.");
        }

        return new GeminiSpeechOutput(pcm, rate, requestId, usage);
    }

    /// <summary>Wraps 16-bit mono PCM in a canonical 44-byte WAV (RIFF) header.</summary>
    public static byte[] ToWav(byte[] pcm, int sampleRate)
    {
        var wav = new byte[44 + pcm.Length];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], pcm.Length);
        pcm.CopyTo(span[44..]);
        return wav;
    }

    private static IEnumerable<JsonElement> AudioEntries(JsonElement root)
    {
        foreach (var step in GeminiJson.Items(root, "steps"))
        {
            if (GeminiJson.Str(step, "type") is not "model_output")
            {
                continue;
            }

            foreach (var content in GeminiJson.Items(step, "content"))
            {
                if (GeminiJson.Str(content, "type") is "audio")
                {
                    yield return content;
                }
            }
        }
    }

    private static bool IsWav(byte[] b)
        => b.Length >= 12 && b.AsSpan(0, 4).SequenceEqual("RIFF"u8) && b.AsSpan(8, 4).SequenceEqual("WAVE"u8);

    /// <summary>Reads a service-supplied WAV: only 16-bit mono PCM is accepted; the data chunk is returned with the rate.</summary>
    private static (byte[] Pcm, int Rate) FromWav(byte[] wav)
    {
        var rate = 0;
        var position = 12;
        while (position + 8 <= wav.Length)
        {
            var id = wav.AsSpan(position, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(position + 4));
            var start = position + 8;
            if (size < 0)
            {
                break;
            }

            if (id.SequenceEqual("fmt "u8) && size >= 16 && start + 16 <= wav.Length)
            {
                var format = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start));
                var channels = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(start + 4));
                var bits = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start + 14));
                if (format != 1 || channels != 1 || bits != 16 || rate <= 0)
                {
                    throw new GeminiException(GeminiErrorCategory.InvalidResponse, "The generated WAV is not 16-bit mono PCM.");
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                var length = Math.Min(size, wav.Length - start);
                return (wav.AsSpan(start, length).ToArray(), rate == 0 ? SampleRate : rate);
            }

            position = start + size + (size & 1);
        }

        throw new GeminiException(GeminiErrorCategory.InvalidResponse, "The generated WAV has no data chunk.");
    }

    /// <summary>The sample rate named by a media type such as <c>audio/l16;rate=24000</c>, else the documented default.</summary>
    private static int RateOf(string? mime)
    {
        if (mime is not null)
        {
            var index = mime.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
            if (index >= 0
                && int.TryParse(mime.AsSpan(index + 5).TrimEnd(';'), NumberStyles.None, CultureInfo.InvariantCulture, out var rate)
                && rate is >= 8000 and <= 48000)
            {
                return rate;
            }
        }

        return SampleRate;
    }

    private static void ThrowIfFailed(JsonElement root)
    {
        var reasons = new List<string?> { GeminiJson.Str(root, "block_reason", "blockReason", "finish_reason", "finishReason") };
        if (GeminiJson.Prop(root, "prompt_feedback", "promptFeedback") is { } feedback)
        {
            reasons.Add(GeminiJson.Str(feedback, "block_reason", "blockReason"));
        }

        var status = GeminiJson.Str(root, "status");
        if (status is not null && !string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add(status);
        }

        var blocked = reasons.FirstOrDefault(reason => GeminiSafety.MentionsSafety(reason));
        if (blocked is not null)
        {
            throw new GeminiException(
                GeminiErrorCategory.SafetyBlocked,
                $"Gemini refused the request for safety reasons ({GeminiErrorMapper.Bounded(blocked)}). The text was not changed and the call is not retried.");
        }

        if (status is not null && status.ToLowerInvariant() is "failed" or "cancelled" or "canceled")
        {
            throw new GeminiException(GeminiErrorCategory.GenerationFailed, $"The Gemini call ended with status {GeminiErrorMapper.Bounded(status)}.");
        }
    }
}
