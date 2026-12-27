using Lari.AI.Core.Shared.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Exceptions;

namespace Lari.AI.Providers.VoiceStudio.Http;

internal sealed class VoiceStudioHttpTransport(VoiceStudioOptions options, HttpClient httpClient)
{
    private const int MaxErrorBytes = 8192;
    private const int MaxProfileResponseBytes = 1024 * 1024;

    public HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var uri = new Uri($"{options.BaseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}", UriKind.Absolute);
        var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }

        return request;
    }

    public async Task<(byte[] Content, string ContentType)> SendAudioAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
            await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(response.Content, options.MaxResponseBytes, timeout.Token).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (bytes.Length == 0 || (contentType is not null && !contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)))
            {
                throw new VoiceStudioException("VoiceStudio returned an empty response or a non-audio content type.", response.StatusCode);
            }

            return (bytes, ResolveContentType(contentType, options.OutputFormat));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VoiceStudioException("The VoiceStudio request timed out.", innerException: exception);
        }
    }

    public async Task<JsonDocument> SendProfileAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
            await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(response.Content, MaxProfileResponseBytes, timeout.Token).ConfigureAwait(false);
            try
            {
                return JsonDocument.Parse(bytes);
            }
            catch (JsonException exception)
            {
                throw new VoiceStudioException("VoiceStudio returned an invalid voice profile response.", response.StatusCode, exception);
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VoiceStudioException("The VoiceStudio request timed out.", innerException: exception);
        }
    }

    /// <summary>Sends a request whose answer body is not read. True on success, false on 404; any other answer throws.</summary>
    public async Task<bool> SendDeleteAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }

            await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VoiceStudioException("The VoiceStudio request timed out.", innerException: exception);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new VoiceStudioException("The local VoiceStudio service could not be reached.", innerException: exception);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // A redirect is never followed: the key was approved for one host only.
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new VoiceStudioException(
                $"VoiceStudio answered with a redirect (HTTP {(int)response.StatusCode}), which is not followed.", response.StatusCode);
        }

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errorBytes = await ReadBoundedAsync(response.Content, MaxErrorBytes, cancellationToken).ConfigureAwait(false);
        var detail = ExtractError(errorBytes) is { } text ? OutboundHttp.Redact(text, options.ApiKey) : null;
        throw new VoiceStudioException(
            string.IsNullOrWhiteSpace(detail)
                ? $"VoiceStudio returned HTTP {(int)response.StatusCode}."
                : $"VoiceStudio returned HTTP {(int)response.StatusCode}: {detail}",
            response.StatusCode);
    }

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        return timeout;
    }

    private static string? ExtractError(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.TryGetProperty("detail", out var detail))
            {
                return detail.ValueKind == JsonValueKind.String ? detail.GetString() : detail.ToString();
            }

            if (json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message))
            {
                return message.GetString();
            }
        }
        catch (JsonException)
        {
            // Keep the bounded response text for diagnostics from compatible services.
        }

        return System.Text.Encoding.UTF8.GetString(bytes).Trim();
    }

    private static string ResolveContentType(string? declared, string outputFormat)
        => declared ?? (outputFormat.ToLowerInvariant() switch
        {
            "mp3" => "audio/mpeg",
            "opus" => "audio/ogg",
            "aac" => "audio/aac",
            "flac" => "audio/flac",
            "wav" => "audio/wav",
            "pcm" => "audio/pcm",
            _ => "application/octet-stream"
        });

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0 and var length && length > limit)
        {
            throw new VoiceStudioException($"VoiceStudio response exceeded the configured {limit}-byte limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > limit)
            {
                throw new VoiceStudioException($"VoiceStudio response exceeded the configured {limit}-byte limit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }
}
