using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Validates the <c>X-Hub-Signature-256</c> header Meta sends with webhook
/// POSTs: HMAC-SHA256 over the <em>raw request body</em> keyed with the app
/// secret, compared in constant time. Must run on the original bytes before
/// any deserialization.
/// </summary>
public static class MetaWebhookSignature
{
    private const string Prefix = "sha256=";

    /// <summary>Checks a webhook signature header against the body.</summary>
    /// <param name="body">The raw request body bytes.</param>
    /// <param name="receivedSignature">The <c>X-Hub-Signature-256</c> header value (<c>sha256=&lt;hex&gt;</c>).</param>
    /// <param name="appSecret">The Meta app secret used as the HMAC key.</param>
    /// <returns><c>true</c> only when the header has the <c>sha256=</c> prefix and equals the HMAC-SHA256 of the body; <c>false</c> when the header or secret is missing or does not match.</returns>
    public static bool IsValid(
        ReadOnlySpan<byte> body,
        string? receivedSignature,
        string? appSecret)
    {
        if (string.IsNullOrWhiteSpace(receivedSignature) ||
            string.IsNullOrEmpty(appSecret) ||
            !receivedSignature.StartsWith(
                Prefix,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var secretBytes = Encoding.UTF8.GetBytes(appSecret);
        var computedHash = HMACSHA256.HashData(secretBytes, body);

        var computedSignature =
            Prefix + Convert.ToHexString(computedHash).ToLowerInvariant();

        var expectedBytes = Encoding.ASCII.GetBytes(computedSignature);
        var receivedBytes = Encoding.ASCII.GetBytes(receivedSignature);

        return expectedBytes.Length == receivedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(
                   expectedBytes,
                   receivedBytes);
    }
}
