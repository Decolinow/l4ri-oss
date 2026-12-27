using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>An answer of the Bot API.</summary>
/// <param name="Ok">The <c>ok</c> field of a 2xx answer.</param>
/// <param name="StatusCode">HTTP status.</param>
/// <param name="Result">The <c>result</c> field; undefined when absent.</param>
/// <param name="Description">Failure text, redacted.</param>
public sealed record TelegramResponse(bool Ok, int StatusCode, JsonElement Result, string Description);

/// <summary>
/// Calls <c>https://api.telegram.org/bot&lt;token&gt;/&lt;method&gt;</c>. The token is part of the path, so the registration
/// turns off the client's request logging and tracing.
/// </summary>
public sealed class TelegramBotApiClient(HttpClient httpClient, IOptions<TelegramOptions> options)
{
    private const string BaseAddress = "https://api.telegram.org";

    /// <summary>Posts <paramref name="body"/> to a Bot API method. Transport failures are thrown.</summary>
    public async Task<TelegramResponse> CallAsync(string method, object body, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(body);
        return await PostAsync(method, content, timeoutSeconds, cancellationToken);
    }

    /// <summary>Posts ready content, such as a file upload, to a Bot API method. Transport failures are thrown.</summary>
    public async Task<TelegramResponse> PostAsync(string method, HttpContent content, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var token = options.Value.IsOn
            ? options.Value.BotToken!
            : throw new InvalidOperationException("The Telegram channel is not configured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseAddress}/bot{token}/{method}")
        {
            Content = content
        };
        var response = await OutboundHttp.SendAsync(httpClient, request, timeoutSeconds, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            var ok = response.IsSuccessStatusCode && root.TryGetProperty("ok", out var flag) && flag.ValueKind == JsonValueKind.True;
            return new TelegramResponse(
                ok,
                (int)response.StatusCode,
                root.TryGetProperty("result", out var result) ? result.Clone() : default,
                ok ? string.Empty : OutboundHttp.SafeText(response.Body, token));
        }
        catch (JsonException)
        {
            return new TelegramResponse(false, (int)response.StatusCode, default, OutboundHttp.SafeText(response.Body, token));
        }
    }

    /// <summary>
    /// Downloads a file named by <c>getFile</c>. Returns null when it is larger than <paramref name="maxBytes"/>: a file is
    /// never cut. Transport failures and refusals are thrown, without the address.
    /// </summary>
    public async Task<byte[]?> DownloadFileAsync(string filePath, long maxBytes, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var token = options.Value.IsOn
            ? options.Value.BotToken!
            : throw new InvalidOperationException("The Telegram channel is not configured.");
        var segments = filePath.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            throw new HttpRequestException("Telegram named a file path that is not accepted.");
        }

        var path = string.Join('/', segments.Select(Uri.EscapeDataString));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        try
        {
            using var response = await httpClient.GetAsync(
                $"{BaseAddress}/file/bot{token}/{path}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Telegram refused the file with status {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OutboundHttpTimeoutException("The Telegram file download timed out.");
        }
    }
}
