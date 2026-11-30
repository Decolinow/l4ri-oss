using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lari.Samples.WhatsAppBot;

/// <summary>
/// Plays the part of Meta: builds webhook payloads in the Cloud API shape, signs them with the app secret
/// (<c>X-Hub-Signature-256</c>) and posts them to the in-process host. All numbers and ids are synthetic.
/// </summary>
public sealed class WhatsAppSimulator(HttpClient client, string appSecret, string verifyToken, string phoneNumberId, TimeProvider clock)
{
    private int _messageSequence;

    /// <summary>Builds the JSON of an inbound text message. The timestamp is the simulated clock unless given.</summary>
    public string TextPayload(string customer, string text, string? messageId = null, DateTimeOffset? at = null)
    {
        messageId ??= string.Create(System.Globalization.CultureInfo.InvariantCulture, $"wamid.IN-{++_messageSequence:D4}");
        return Envelope(new
        {
            messaging_product = "whatsapp",
            metadata = new { display_phone_number = "0000000000", phone_number_id = phoneNumberId },
            contacts = new[] { new { profile = new { name = "Cliente de Teste" }, wa_id = customer } },
            messages = new[]
            {
                new
                {
                    from = customer,
                    id = messageId,
                    timestamp = Unix(at),
                    type = "text",
                    text = new { body = text }
                }
            }
        });
    }

    /// <summary>Builds the JSON of a delivery status (<c>sent</c>, <c>delivered</c> or <c>read</c>) for an outbound message id.</summary>
    public string StatusPayload(string customer, string outboundMessageId, string status, DateTimeOffset? at = null)
        => Envelope(new
        {
            messaging_product = "whatsapp",
            metadata = new { display_phone_number = "0000000000", phone_number_id = phoneNumberId },
            statuses = new[]
            {
                new { id = outboundMessageId, status, timestamp = Unix(at), recipient_id = customer }
            }
        });

    /// <summary>Posts a body with a valid signature. Returns the HTTP status code.</summary>
    public Task<HttpStatusCode> PostSignedAsync(string body, CancellationToken cancellationToken)
        => PostAsync(body, Sign(body), cancellationToken);

    /// <summary>Posts a body with the given signature header (or none). Returns the HTTP status code.</summary>
    public async Task<HttpStatusCode> PostAsync(string body, string? signature, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/whatsapp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (signature is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", signature);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

    /// <summary>Calls the subscription verification endpoint. Returns the status code and the body.</summary>
    public async Task<(HttpStatusCode Status, string Body)> VerifyAsync(
        string token, string challenge, CancellationToken cancellationToken)
    {
        var query = $"?hub.mode=subscribe&hub.verify_token={Uri.EscapeDataString(token)}&hub.challenge={Uri.EscapeDataString(challenge)}";
        using var response = await client.GetAsync("/webhooks/whatsapp" + query, cancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>Verification with the configured token.</summary>
    public Task<(HttpStatusCode Status, string Body)> VerifyWithConfiguredTokenAsync(
        string challenge, CancellationToken cancellationToken)
        => VerifyAsync(verifyToken, challenge, cancellationToken);

    /// <summary>The <c>sha256=</c> signature of a body under the app secret.</summary>
    public string Sign(string body)
        => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(body)))
            .ToLowerInvariant();

    private string Unix(DateTimeOffset? at)
        => (at ?? clock.GetUtcNow()).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Envelope(object value)
        => JsonSerializer.Serialize(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { id = "WABA-0001", changes = new[] { new { field = "messages", value } } } }
        });
}
