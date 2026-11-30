using System.Security.Cryptography;
using System.Text;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Webhooks;

/// <summary>
/// WhatsApp webhook surface. The <c>POST</c> path is deliberately thin: read
/// the raw body, validate the HMAC signature, persist to the durable inbox,
/// return <c>200</c>. No normalization, media download, or agent/LLM call
/// happens here. Hosts reach this via the
/// <c>MapWhatsAppWebhooks</c> extension in the DI composition root.
/// </summary>
public static class WhatsAppWebhookEndpoints
{
    /// <summary>Maps the webhook group at <paramref name="pathPrefix"/>: <c>GET</c> for subscription verification and <c>POST</c> for receiving payloads, both anonymous (authenticated by the verify token and the HMAC signature instead).</summary>
    /// <param name="endpoints">The route builder to extend.</param>
    /// <param name="pathPrefix">Route prefix of the group (default <c>/webhooks/whatsapp</c>).</param>
    /// <returns>The same <paramref name="endpoints"/> for chaining.</returns>
    /// <remarks>
    /// <c>GET</c> answers the challenge as <c>text/plain</c> when <c>hub.mode</c> is <c>subscribe</c> and <c>hub.verify_token</c> matches the configured verify token (constant-time compare); otherwise 401.
    /// <c>POST</c> answers 413 when the body exceeds <c>MaxInboundPayloadBytes</c>, 401 when the signature is invalid, 503 when the inbox cannot store the payload, and 200 once it is stored.
    /// </remarks>
    public static IEndpointRouteBuilder MapWhatsAppWebhooks(
        IEndpointRouteBuilder endpoints,
        string pathPrefix = "/webhooks/whatsapp")
    {
        var group = endpoints.MapGroup(pathPrefix);
        group.MapGet(string.Empty, HandleVerify).AllowAnonymous();
        group.MapPost(string.Empty, HandleReceive).AllowAnonymous();
        return endpoints;
    }

    /// <summary>Meta webhook subscription verification (hub.mode/challenge).</summary>
    private static IResult HandleVerify(
        HttpRequest request,
        IOptions<WhatsAppOptions> options)
    {
        var mode = request.Query["hub.mode"].ToString();
        var token = request.Query["hub.verify_token"].ToString();
        var challenge = request.Query["hub.challenge"].ToString();

        var expected = options.Value.VerifyToken;
        if (!string.Equals(mode, "subscribe", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(expected) ||
            !FixedTimeEquals(token, expected))
        {
            return Results.Unauthorized();
        }

        return Results.Text(challenge, "text/plain");
    }

    /// <summary>
    /// Webhook receive: size gate → validate → persist → 200. The size gate runs
    /// before the signature check, and it is applied before the body is buffered,
    /// so an unauthenticated caller cannot make the endpoint hold an oversized payload.
    /// </summary>
    private static async Task<IResult> HandleReceive(
        HttpRequest request,
        IOptions<WhatsAppOptions> options,
        IWhatsAppWebhookInbox inbox,
        CancellationToken cancellationToken)
    {
        var maxBytes = options.Value.MaxInboundPayloadBytes;
        if (request.ContentLength is { } declaredLength && declaredLength > maxBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await BoundedStreamReader.ReadUpToAsync(request.Body, maxBytes, cancellationToken);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var signature = request.Headers["X-Hub-Signature-256"].ToString();

        if (!MetaWebhookSignature.IsValid(body, signature, options.Value.AppSecret))
        {
            return Results.Unauthorized();
        }

        try
        {
            await inbox.StoreAsync(
                body,
                signature,
                DateTimeOffset.UtcNow,
                cancellationToken);
        }
        catch
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok();
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);

        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
