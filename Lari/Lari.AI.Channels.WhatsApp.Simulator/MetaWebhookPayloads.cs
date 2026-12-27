using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Channels.WhatsApp.Simulator;

/// <summary>The outer shape and the signature of a Cloud API webhook, shared by everything here that plays Meta.</summary>
internal static class MetaWebhookPayloads
{
    public static string Envelope(object value)
        => JsonSerializer.Serialize(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { id = "WABA-0001", changes = new[] { new { field = "messages", value } } } }
        });

    public static string Sign(string body, string appSecret)
        => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(body)))
            .ToLowerInvariant();

    public static string Unix(DateTimeOffset at) => at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
