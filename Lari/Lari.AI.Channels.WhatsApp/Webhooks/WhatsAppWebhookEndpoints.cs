using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.ChannelSettings;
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
    private static async Task<IResult> HandleVerify(
        HttpRequest request,
        WhatsAppTenantSettingsService settings,
        CancellationToken cancellationToken)
    {
        var mode = request.Query["hub.mode"].ToString();
        var token = request.Query["hub.verify_token"].ToString();
        var challenge = request.Query["hub.challenge"].ToString();

        var expected = await settings.HostVerifyTokenAsync(cancellationToken);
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
        WhatsAppTenantSettingsService settings,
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

        var (appSecret, off) = await SigningAsync(body, options.Value, settings, cancellationToken);
        if (!MetaWebhookSignature.IsValid(body, signature, appSecret))
        {
            return Results.Unauthorized();
        }

        // A number that was turned off is acknowledged, so Meta does not send it again, and nothing is kept.
        if (off)
        {
            return Results.Ok();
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

    // The numbers in the unverified body only choose which secret must have signed it, and all of them must belong to the same
    // tenant: otherwise one tenant's secret could sign events for another tenant's number.
    private static async ValueTask<(string? AppSecret, bool Off)> SigningAsync(
        byte[] body, WhatsAppOptions host, WhatsAppTenantSettingsService settings, CancellationToken cancellationToken)
    {
        var numbers = PhoneNumberIds(body);
        (string Tenant, string? Secret, bool Off)? chosen = null;
        foreach (var number in numbers)
        {
            var account = await settings.FindSavedAccountAsync(number, cancellationToken);
            var next = account is null
                ? (host.TenantId, host.AppSecret, host.Mode == WhatsAppMode.Off)
                : (account.TenantId, account.AppSecret, account.Mode == WhatsAppMode.Off);
            if (chosen is { } first && first != next)
            {
                return (null, false);
            }

            chosen = next;
        }

        var (tenant, secret, off) = chosen!.Value;
        // A turned-off number keeps no secret of its own: the host's proves the sender for the host's tenant only.
        return (off && secret is null && tenant == host.TenantId ? host.AppSecret : secret, off);
    }

    private static HashSet<string> PhoneNumberIds(byte[] body)
    {
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var entry in Items(document.RootElement, "entry"))
            {
                foreach (var change in Items(entry, "changes"))
                {
                    // A change that names no number belongs to the host's tenant, so it counts as the empty number.
                    numbers.Add(change.ValueKind == JsonValueKind.Object && change.TryGetProperty("value", out var value)
                        && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("metadata", out var metadata)
                        && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("phone_number_id", out var id)
                        && id.ValueKind == JsonValueKind.String
                            ? id.GetString()!
                            : string.Empty);
                }
            }
        }
        catch (JsonException)
        {
            // Judged with the host's secret; the worker rejects what it cannot read.
        }

        if (numbers.Count == 0)
        {
            numbers.Add(string.Empty);
        }

        return numbers;

        static IEnumerable<JsonElement> Items(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                : [];
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);

        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
