using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>
/// The webhook: anonymous to ASP.NET Core and authenticated by the <c>X-Telegram-Bot-Api-Secret-Token</c> header. It only
/// queues the update.
/// </summary>
public static class TelegramWebhookEndpoint
{
    /// <summary>The header Telegram sends the secret in.</summary>
    public const string SecretHeader = "X-Telegram-Bot-Api-Secret-Token";

    private const int MaxBodyBytes = 256 * 1024;

    /// <summary>
    /// 404 when the webhook is not configured, 401 for a wrong secret, 413 for a large body, 400 for a body that is not
    /// JSON, 503 when the queue is full, otherwise 200.
    /// </summary>
    public static async Task<IResult> HandleAsync(
        HttpRequest request,
        IOptions<TelegramOptions> options,
        TelegramWebhookQueue queue,
        CancellationToken cancellationToken)
    {
        if (!options.Value.WebhookReady)
        {
            return Results.NotFound();
        }

        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(request.Headers[SecretHeader].ToString()),
            Encoding.UTF8.GetBytes(options.Value.WebhookSecret!)))
        {
            return Results.Unauthorized();
        }

        using var body = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (body.Length + read > MaxBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            body.Write(chunk, 0, read);
        }

        try
        {
            using var update = JsonDocument.Parse(body.ToArray());
            return queue.TryAdd(update.RootElement.Clone())
                ? Results.Ok()
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
    }
}
