using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Exceptions;

namespace Lari.AI.Providers.OpenAI.Speech;

/// <summary>
/// OpenAI-compatible text-to-speech: <c>POST {BaseUrl}/audio/speech</c> with the key as a bearer token. The response
/// body is the audio itself, so it is read as bytes under a size cap. The key is only ever sent as a header: it is not
/// put in the URL, a log line or an exception message. A rate-limit answer is retried up to
/// <see cref="OpenAISpeechOptions.MaxRetries"/> times. A server answer (5xx) or a timeout after the request was sent is
/// never retried because the call may already have been billed: it surfaces with
/// <see cref="OpenAISpeechException.IsOutcomeUnknown"/> set.
/// </summary>
/// <remarks>The speech endpoint reports no usage, so <see cref="SpeechSynthesisResult.Usage"/> is null.</remarks>
public sealed class OpenAISpeechSynthesisClient(OpenAISpeechOptions options, HttpClient httpClient) : ISpeechSynthesisClient
{
    private const string ProviderName = "openai-speech";
    private const int MaxRequestIdLength = 64;
    private const int MaxErrorCharacters = 500;

    /// <summary>Waits between retries; replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    private static readonly HashSet<string> Formats =
        new(StringComparer.OrdinalIgnoreCase) { "mp3", "opus", "aac", "flac", "wav", "pcm" };

    /// <inheritdoc/>
    /// <remarks>
    /// Model, voice and format come from the request (<c>ModelId</c>, <c>VoiceProfileId</c>, <c>OutputFormat</c>) or else the options; the request settings <c>speed</c> (0.25 to 4) and <c>instructions</c> override the options.
    /// Blank or too long text, an unsupported format and an invalid speed throw <see cref="ArgumentException"/>. Failures throw <see cref="OpenAISpeechException"/>; a JSON, text or empty body, or one above
    /// <see cref="OpenAISpeechOptions.MaxResponseBytes"/>, is rejected. The result carries the audio bytes and an empty storage key.
    /// </remarks>
    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            throw new ArgumentException("The text to speak cannot be blank.", nameof(request));
        }

        if (request.Text.Length > options.MaxTextCharacters)
        {
            throw new ArgumentException(
                $"The text has {request.Text.Length} characters; the limit is {options.MaxTextCharacters}.", nameof(request));
        }

        var model = string.IsNullOrWhiteSpace(request.ModelId) ? options.Model : request.ModelId.Trim();
        var voice = string.IsNullOrWhiteSpace(request.VoiceProfileId) ? options.DefaultVoiceId : request.VoiceProfileId.Trim();
        var format = string.IsNullOrWhiteSpace(request.OutputFormat) ? options.ResponseFormat : request.OutputFormat.Trim();
        if (!Formats.Contains(format))
        {
            throw new ArgumentException(
                $"The output format '{format}' is not supported; use one of {string.Join(", ", Formats.Order())}.", nameof(request));
        }

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["input"] = request.Text,
            ["voice"] = voice,
            ["response_format"] = format.ToLowerInvariant()
        };
        var speed = ReadSpeed(request);
        if (speed is not null)
        {
            body["speed"] = speed;
        }

        var instructions = request.Settings is not null && request.Settings.TryGetValue("instructions", out var raw)
            && !string.IsNullOrWhiteSpace(raw)
                ? raw
                : options.Instructions;
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            body["instructions"] = instructions;
        }

        var uri = new Uri($"{options.BaseUrl.TrimEnd('/')}/audio/speech");

        // One deadline covers every attempt and every wait between them.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var total = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(total);
        for (var attempt = 0; ; attempt++)
        {
            OpenAISpeechException failure;
            {
                var timeout = deadline;
                try
                {
                    using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };
                    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
                    message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
                    using var response = await httpClient.SendAsync(
                        message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        return await ReadAudioAsync(response, model, format, timeout.Token).ConfigureAwait(false);
                    }

                    failure = await MapFailureAsync(response, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new OpenAISpeechException(
                        "The speech call did not finish in time; it may still have been processed and billed.",
                        OpenAISpeechErrorCategory.Unknown,
                        isOutcomeUnknown: true,
                        innerException: exception);
                }
                catch (HttpRequestException exception) when (exception is not OpenAISpeechException)
                {
                    throw new OpenAISpeechException(
                        Redact($"The speech call failed: {exception.Message}"),
                        OpenAISpeechErrorCategory.Unavailable,
                        isOutcomeUnknown: true);
                }
            }

            if (!failure.IsRetryable || attempt >= options.MaxRetries)
            {
                throw failure;
            }

            // A server-sent delay is capped; a wait that would not fit in the call deadline ends the call now.
            var maxWait = TimeSpan.FromSeconds(Math.Max(0, options.MaxRetryAfterSeconds));
            var delay = failure.RetryAfter is { } requested
                ? (requested > maxWait ? maxWait : requested)
                : TimeSpan.FromSeconds(Math.Min(options.RetryBaseDelaySeconds * Math.Pow(2, attempt), maxWait.TotalSeconds));
            if (delay >= total - System.Diagnostics.Stopwatch.GetElapsedTime(started))
            {
                throw failure;
            }

            if (delay > TimeSpan.Zero)
            {
                await Delay(delay, deadline.Token).ConfigureAwait(false);
            }
        }
    }

    private double? ReadSpeed(SpeechSynthesisRequest request)
    {
        var value = options.Speed;
        if (request.Settings is not null && request.Settings.TryGetValue("speed", out var raw))
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new ArgumentException("The speech setting 'speed' is not a number.", nameof(request));
            }

            value = parsed;
        }

        if (value is < 0.25 or > 4.0)
        {
            throw new ArgumentException("The speech setting 'speed' must be between 0.25 and 4.", nameof(request));
        }

        return value;
    }

    private async Task<SpeechSynthesisResult> ReadAudioAsync(
        HttpResponseMessage response, string model, string format, CancellationToken cancellationToken)
    {
        var declared = response.Content.Headers.ContentType?.MediaType;
        if (declared is not null
            && (declared.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
                || declared.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"The speech endpoint answered with '{declared}' instead of audio.");
        }

        var audio = await ReadBoundedAsync(response.Content, options.MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        if (audio.Length == 0)
        {
            throw new InvalidDataException("The speech endpoint returned an empty body.");
        }

        var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? SanitizeRequestId(ids.FirstOrDefault()) : null;
        var contentType = ResolveContentType(declared, format);
        return new SpeechSynthesisResult(
            StorageKey: string.Empty,
            ContentType: contentType,
            ProviderName: ProviderName,
            ModelId: model,
            Content: audio,
            ProviderRequestId: requestId,
            // The pcm format is raw 16-bit mono at 24 kHz.
            DurationSeconds: AudioDuration.TryReadSeconds(audio, contentType, pcmSampleRate: 24000));
    }

    /// <summary>The id is kept only when it is short and made of plain id characters; anything else is dropped.</summary>
    private static string? SanitizeRequestId(string? value)
        => value is { Length: > 0 and <= MaxRequestIdLength } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
            ? value
            : null;

    private static string ResolveContentType(string? declared, string format)
    {
        if (!string.IsNullOrWhiteSpace(declared) && declared.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            return declared;
        }

        return format.ToLowerInvariant() switch
        {
            "mp3" => "audio/mpeg",
            "opus" => "audio/ogg",
            "aac" => "audio/aac",
            "flac" => "audio/flac",
            "wav" => "audio/wav",
            "pcm" => "audio/L16",
            _ => "application/octet-stream"
        };
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                throw TooLarge(maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static InvalidDataException TooLarge(long maxBytes)
        => new($"The speech response exceeds the maximum size of {maxBytes} bytes.");

    private async Task<OpenAISpeechException> MapFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            body = await ReadErrorBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The status code is enough to classify the failure.
        }

        var (message, code) = ExtractDetail(body);
        var status = response.StatusCode;
        var category = Categorize(status, code);
        var text = $"The speech request failed ({(int)status} {category})"
            + (string.IsNullOrWhiteSpace(message) ? "." : $": {message}");
        // A server failure on this POST can arrive after the speech was made and charged, so it is never sent again.
        return new OpenAISpeechException(
            Redact(text), category, status, RetryAfter(response), isOutcomeUnknown: (int)status >= 500);
    }

    private static OpenAISpeechErrorCategory Categorize(HttpStatusCode status, string? code) => (int)status switch
    {
        429 when string.Equals(code, "insufficient_quota", StringComparison.OrdinalIgnoreCase)
            => OpenAISpeechErrorCategory.QuotaExhausted,
        429 or 408 or 409 => OpenAISpeechErrorCategory.RateLimited,
        400 or 413 or 422 => OpenAISpeechErrorCategory.InvalidRequest,
        401 or 403 => OpenAISpeechErrorCategory.Unauthorized,
        404 => OpenAISpeechErrorCategory.NotFound,
        >= 500 => OpenAISpeechErrorCategory.Unavailable,
        _ => OpenAISpeechErrorCategory.Unknown
    };

    private string Redact(string text)
        => string.IsNullOrEmpty(options.ApiKey) ? text : text.Replace(options.ApiKey, "[redacted]", StringComparison.Ordinal);

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private static async Task<string> ReadErrorBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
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

        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
        return text.Length <= MaxErrorCharacters ? text : text[..MaxErrorCharacters];
    }

    /// <summary>Extracts <c>error.message</c> and <c>error.code</c>; falls back to the bounded raw text.</summary>
    private static (string Message, string? Code) ExtractDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (string.Empty, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString() ?? string.Empty
                        : string.Empty;
                    var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString()
                        : null;
                    return (message, code);
                }

                if (error.ValueKind == JsonValueKind.String)
                {
                    return (error.GetString() ?? string.Empty, null);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the bounded raw text.
        }

        return (body, null);
    }
}
