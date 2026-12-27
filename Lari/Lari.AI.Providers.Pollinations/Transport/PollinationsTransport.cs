using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Exceptions;

namespace Lari.AI.Providers.Pollinations.Transport;

internal static class PollinationsTransport
{
    // Handler of every client built without a supplied HttpClient: it never follows a redirect, so the optional bearer key
    // that ConfigureHttpClient sets as a default header cannot be replayed to another host. Each client still gets its own HttpClient.
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    public static HttpClient CreateFallbackClient() => new(SharedHandler, disposeHandler: false);

    public static void ConfigureHttpClient(HttpClient client, PollinationsOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        client.BaseAddress ??= new Uri(options.BaseUrl.TrimEnd('/') + "/");
        if (!string.IsNullOrWhiteSpace(options.ApiKey) && client.DefaultRequestHeaders.Authorization is null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    /// <summary>
    /// Sends a request, retrying transient failures only when
    /// <paramref name="retryTransient"/> is set. Retries are opt-in: pass
    /// <c>true</c> only for idempotent reads. Generation requests (image, video,
    /// speech, chat and embedding POSTs) are sent once, because a 504 can arrive
    /// after the provider has completed and billed the job.
    /// </summary>
    public static async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        Func<HttpRequestMessage> requestFactory,
        PollinationsOptions options,
        CancellationToken cancellationToken,
        bool retryTransient = false)
    {
        var maxAttempts = retryTransient ? Math.Max(1, options.MaxRetries) : 1;

        for (var attempt = 1; ; attempt++)
        {
            using var request = requestFactory();
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await DelayAsync(null, attempt, options, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (response.IsSuccessStatusCode || !retryTransient || !IsTransient(response.StatusCode) || attempt >= maxAttempts)
            {
                return response;
            }

            var retryAfter = GetRetryAfter(response.Headers);
            response.Dispose();
            await DelayAsync(retryAfter, attempt, options, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<PollinationsException> CreateExceptionAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        // The key of this very request: a service that echoes it must not get it into the exception.
        var detail = TryReadErrorMessage(payload) is { } text
            ? OutboundHttp.Redact(text, response.RequestMessage?.Headers.Authorization?.Parameter)
            : null;
        var category = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PollinationsErrorCategory.Unauthorized,
            HttpStatusCode.PaymentRequired => PollinationsErrorCategory.BudgetExceeded,
            HttpStatusCode.TooManyRequests => PollinationsErrorCategory.RateLimited,
            HttpStatusCode.RequestEntityTooLarge => PollinationsErrorCategory.ContextLimitExceeded,
            HttpStatusCode.BadRequest when TryReadErrorCode(payload) == "context_length_exceeded"
                || ContextOverflowMessage.Matches(detail) => PollinationsErrorCategory.ContextLimitExceeded,
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => PollinationsErrorCategory.InvalidRequest,
            HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.ServiceUnavailable => PollinationsErrorCategory.ModelUnavailable,
            _ => PollinationsErrorCategory.InternalError
        };

        var message = string.IsNullOrWhiteSpace(detail)
            ? $"Pollinations {operation} failed with HTTP {(int)response.StatusCode}."
            : $"Pollinations {operation} failed with HTTP {(int)response.StatusCode}: {Bounded(detail)}";

        return new PollinationsException(message, response.StatusCode, category, GetRetryAfter(response.Headers));
    }

    public static string BuildDataUri(string contentType, byte[] content)
        => $"data:{(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType)};base64,{Convert.ToBase64String(content)}";

    public static CancellationTokenSource CreateTimeoutToken(
        CancellationToken cancellationToken,
        int timeoutSeconds)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutSeconds > 0)
        {
            source.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        }

        return source;
    }

    public static string Bounded(string? value)
        => string.IsNullOrWhiteSpace(value) ? "provider returned no details" : value[..Math.Min(value.Length, 500)];

    private static bool IsTransient(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static TimeSpan? GetRetryAfter(HttpResponseHeaders headers)
    {
        if (headers.RetryAfter?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            return delta;
        }

        if (headers.RetryAfter?.Date is { } date)
        {
            var calculated = date - DateTimeOffset.UtcNow;
            return calculated > TimeSpan.Zero ? calculated : TimeSpan.Zero;
        }

        return null;
    }

    private static async Task DelayAsync(
        TimeSpan? retryAfter,
        int attempt,
        PollinationsOptions options,
        CancellationToken cancellationToken)
    {
        var backoff = retryAfter ?? TimeSpan.FromSeconds(
            Math.Max(1, options.RetryBaseDelaySeconds) * Math.Pow(2, attempt - 1));
        var bounded = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds, 60));
        await Task.Delay(bounded, cancellationToken).ConfigureAwait(false);
    }

    private static string? TryReadErrorCode(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadErrorMessage(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String)
                    {
                        return error.GetString();
                    }

                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var nested))
                    {
                        return nested.GetString();
                    }
                }

                if (root.TryGetProperty("message", out var message))
                {
                    return message.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // A proxy may return plain text; the bounded raw payload is still useful.
        }

        return payload;
    }
}
