using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Providers.LocalSpeech.Configuration;

namespace Lari.AI.Providers.LocalSpeech.Http;

internal sealed record LocalSpeechResponse(byte[] Content, string? ContentType, long? DurationMilliseconds);

internal sealed class LocalSpeechTransport(LocalSpeechConnection connection, HttpClient httpClient)
{
    private const int MaxErrorBytes = 8192;

    public async Task<LocalSpeechResponse> PostAsync(string relativePath, HttpContent content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, connection.Resolve(relativePath)) { Content = content };
        if (connection.Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(connection.Options.TimeoutSeconds));
        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadBoundedAsync(response.Content, MaxErrorBytes, timeout.Token).ConfigureAwait(false);
                throw Failure(response.StatusCode, error);
            }

            var bytes = await ReadBoundedAsync(response.Content, connection.Options.MaxResponseBytes, timeout.Token).ConfigureAwait(false);
            return new LocalSpeechResponse(
                bytes,
                response.Content.Headers.ContentType?.MediaType,
                response.Headers.TryGetValues("X-Duration-Ms", out var values) && long.TryParse(values.FirstOrDefault(), out var ms) ? ms : null);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, "The voice service did not answer in time.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, "The voice service could not be reached.", exception);
        }
    }

    private LariException Failure(HttpStatusCode status, byte[] body)
    {
        var (code, message) = ReadError(body);
        var category = (int)status switch
        {
            400 or 411 or 413 or 415 or 422 => LariErrorCategory.InvalidRequest,
            401 or 403 => LariErrorCategory.Unauthorized,
            503 or 504 => LariErrorCategory.ModelUnavailable,
            _ => LariErrorCategory.ProviderError
        };
        var detail = code is null ? string.Empty : $" ({code}): {OutboundHttp.Redact(message ?? string.Empty, connection.Token)}";
        return new LariException(category, $"The voice service returned HTTP {(int)status}{detail}");
    }

    private static (string? Code, string? Message) ReadError(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.GetProperty("error");
            return (error.GetProperty("code").GetString(), error.GetProperty("message").GetString());
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > limit)
            {
                throw new LariException(LariErrorCategory.ProviderError, $"The voice service response exceeded {limit} bytes.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }
}
