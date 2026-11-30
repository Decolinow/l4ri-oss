using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// The tokens of one connection: the one JSON document kept as a sealed tenant secret under the reserved key. One value means one
/// write replaces the access and the refresh token together, which matters when the authorization server rotates the refresh
/// token. <see cref="Epoch"/> is the fencing token of the lock under which it was written (0 when the lock service issues none).
/// This type never appears in a log, an exception, an audit entry or a response.
/// </summary>
public sealed record McpOAuthTokenSet(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, string TokenType, long Epoch)
{
    /// <summary>Serializes the tokens to JSON.</summary>
    public string ToJson()
    {
        var json = new JsonObject
        {
            ["access_token"] = AccessToken,
            ["token_type"] = TokenType,
            ["epoch"] = Epoch
        };
        if (!string.IsNullOrEmpty(RefreshToken))
        {
            json["refresh_token"] = RefreshToken;
        }

        if (ExpiresAt is { } expires)
        {
            json["expires_at"] = expires.ToUnixTimeSeconds();
        }

        return json.ToJsonString();
    }

    /// <summary>Parses the stored document; <c>null</c> when it is not one (the message of a failure never quotes the text).</summary>
    public static McpOAuthTokenSet? TryParse(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject json
                || json["access_token"]?.GetValue<string>() is not { Length: > 0 } access)
            {
                return null;
            }

            DateTimeOffset? expires = json["expires_at"] is JsonValue value && value.TryGetValue<long>(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
            return new McpOAuthTokenSet(
                access,
                json["refresh_token"]?.GetValue<string>(),
                expires,
                json["token_type"]?.GetValue<string>() ?? "Bearer",
                json["epoch"] is JsonValue epoch && epoch.TryGetValue<long>(out var number) ? number : 0);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public override string ToString() => "McpOAuthTokenSet";
}
