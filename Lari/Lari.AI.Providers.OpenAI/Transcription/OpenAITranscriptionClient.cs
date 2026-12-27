using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.OpenAI.Configuration;

namespace Lari.AI.Providers.OpenAI.Transcription;

/// <summary>
/// OpenAI-compatible speech-to-text: <c>POST {BaseUrl}/audio/transcriptions</c> as multipart form data with <c>response_format=verbose_json</c>,
/// so the answer carries the timed segments, the language and the audio duration. The key goes only in the <c>Authorization</c> header. The call
/// is paid for, so it is sent once under one deadline; a timeout after the request left reports that the outcome is unknown.
/// </summary>
public sealed class OpenAITranscriptionClient(OpenAITranscriptionOptions options, HttpClient httpClient) : ITranscriptionClient
{
    private const string ProviderName = "openai-transcription";
    private const int MaxErrorCharacters = 300;
    private const int MaxRequestIdLength = 64;

    /// <inheritdoc/>
    /// <remarks>
    /// Empty audio, audio above <see cref="OpenAITranscriptionOptions.MaxAudioBytes"/> and a base URL that is not https on an allowed host throw
    /// <see cref="ArgumentException"/> before any request. A failed status throws <see cref="HttpRequestException"/> with the status code and no key in
    /// the message; an answer above <see cref="OpenAITranscriptionOptions.MaxResponseBytes"/> or one that is not the expected JSON throws <see cref="InvalidDataException"/>.
    /// </remarks>
    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Audio is not { Length: > 0 })
        {
            throw new ArgumentException("The audio to transcribe cannot be empty.", nameof(request));
        }

        if (request.Audio.Length > options.MaxAudioBytes)
        {
            throw new ArgumentException(
                $"The audio has {request.Audio.Length} bytes; the limit is {options.MaxAudioBytes}.", nameof(request));
        }

        var uri = BuildUri();
        var model = string.IsNullOrWhiteSpace(request.ModelId) ? options.Model : request.ModelId.Trim();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("segment"), "timestamp_granularities[]");
        if (!string.IsNullOrWhiteSpace(request.Language))
        {
            form.Add(new StringContent(request.Language.Trim()), "language");
        }

        if (!string.IsNullOrWhiteSpace(request.Prompt))
        {
            form.Add(new StringContent(request.Prompt), "prompt");
        }

        var file = new ByteArrayContent(request.Audio);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", SafeFileName(request));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
            using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, deadline.Token).ConfigureAwait(false);
            }

            var payload = await ReadBoundedAsync(response.Content, options.MaxResponseBytes, deadline.Token).ConfigureAwait(false);
            return Parse(payload, model, RequestId(response));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException(
                "The transcription call did not finish in time; it may still have been processed and billed.", exception);
        }
    }

    private Uri BuildUri()
    {
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The transcription base URL must be an absolute https URL.");
        }

        var allowed = options.AllowedBaseHosts.Any(host =>
            baseUri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            || baseUri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
        if (!allowed)
        {
            throw new ArgumentException($"The transcription host '{baseUri.Host}' is not on the allowed list.");
        }

        return new Uri($"{options.BaseUrl.TrimEnd('/')}/audio/transcriptions");
    }

    private static string SafeFileName(TranscriptionRequest request)
    {
        var name = Path.GetFileName(request.FileName ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(name) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            return name;
        }

        return request.ContentType.ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" => "audio.mp3",
            "audio/wav" or "audio/x-wav" or "audio/wave" => "audio.wav",
            "audio/ogg" => "audio.ogg",
            "audio/flac" => "audio.flac",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "audio.m4a",
            "audio/webm" => "audio.webm",
            _ => "audio.bin"
        };
    }

    private static string? RequestId(HttpResponseMessage response)
        => response.Headers.TryGetValues("x-request-id", out var ids)
           && ids.FirstOrDefault() is { Length: > 0 and <= MaxRequestIdLength } id
           && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
            ? id
            : null;

    private TranscriptionResult Parse(byte[] payload, string model, string? requestId)
    {
        VerboseResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<VerboseResponse>(payload);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The transcription endpoint did not answer with the expected JSON.", exception);
        }

        if (parsed?.Text is null)
        {
            throw new InvalidDataException("The transcription endpoint answered without a text.");
        }

        var segments = (parsed.Segments ?? [])
            .Where(segment => segment.Text is not null)
            .Select(segment => new TranscriptionSegment(segment.Start, segment.End, segment.Text!.Trim()))
            .ToArray();
        var usage = parsed.Usage is { } u && (u.InputTokens is not null || u.OutputTokens is not null || u.TotalTokens is not null)
            ? new GenerationUsage(u.InputTokens, u.OutputTokens, u.TotalTokens)
            : null;
        return new TranscriptionResult(
            parsed.Text.Trim(),
            segments,
            ProviderName,
            model,
            parsed.Language,
            parsed.Duration is > 0 ? parsed.Duration : null,
            requestId,
            usage);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new InvalidDataException($"The transcription response exceeds the maximum size of {maxBytes} bytes.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maxBytes)
            {
                throw new InvalidDataException($"The transcription response exceeds the maximum size of {maxBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private async Task<HttpRequestException> FailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxErrorCharacters * 4];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            body = Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The status code is enough.
        }

        var text = $"The transcription request failed ({(int)response.StatusCode})"
            + (body.Length == 0 ? "." : ": " + (body.Length <= MaxErrorCharacters ? body : body[..MaxErrorCharacters]));
        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            text = text.Replace(options.ApiKey, "[redacted]", StringComparison.Ordinal);
        }

        return new HttpRequestException(text, null, response.StatusCode);
    }

    private sealed record VerboseResponse(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("language")] string? Language,
        [property: JsonPropertyName("duration")] double? Duration,
        [property: JsonPropertyName("segments")] List<VerboseSegment>? Segments,
        [property: JsonPropertyName("usage")] VerboseUsage? Usage);

    private sealed record VerboseSegment(
        [property: JsonPropertyName("start")] double Start,
        [property: JsonPropertyName("end")] double End,
        [property: JsonPropertyName("text")] string? Text);

    private sealed record VerboseUsage(
        [property: JsonPropertyName("input_tokens")] long? InputTokens,
        [property: JsonPropertyName("output_tokens")] long? OutputTokens,
        [property: JsonPropertyName("total_tokens")] long? TotalTokens);
}
