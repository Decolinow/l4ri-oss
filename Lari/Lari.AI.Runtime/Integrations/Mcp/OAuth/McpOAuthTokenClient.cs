using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>A parsed answer of a token endpoint.</summary>
public sealed record McpOAuthTokenResponse(string AccessToken, string? RefreshToken, int? ExpiresInSeconds, string? Scope);

/// <summary>
/// The token endpoint refused a request or could not be reached. <see cref="Code"/> is the RFC 6749 error code (a closed set,
/// never free text), <see cref="IsTransient"/> is true for a network error, a <c>5xx</c> or a <c>429</c>: the grant is still good.
/// The message carries no token, code or secret.
/// </summary>
public sealed class McpOAuthTokenException(string code, string message, bool isTransient) : McpOAuthException(message)
{
    /// <summary>The error code the token endpoint returned.</summary>
    public string Code { get; } = code;

    /// <summary>Whether the failure may go away on a retry.</summary>
    public bool IsTransient { get; } = isTransient;
}

/// <summary>The requests to a token endpoint: the code exchange and the refresh (RFC 6749 sections 4.1.3 and 6) with the <c>resource</c> parameter (RFC 8707).</summary>
public sealed partial class McpOAuthTokenClient(McpOAuthHttpClient http)
{
    [GeneratedRegex("^[a-z_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCodePattern();

    /// <summary>Exchanges an authorization code for tokens at the token endpoint.</summary>
    public Task<McpOAuthTokenResponse> ExchangeCodeAsync(
        string tokenEndpoint,
        string clientId,
        string? clientSecret,
        string authMethod,
        string code,
        string codeVerifier,
        string redirectUri,
        string resource,
        CancellationToken cancellationToken)
        => SendAsync(
            tokenEndpoint,
            clientId,
            clientSecret,
            authMethod,
            [
                new("grant_type", "authorization_code"),
                new("code", code),
                new("redirect_uri", redirectUri),
                new("code_verifier", codeVerifier),
                new("resource", resource)
            ],
            redactions: [code, codeVerifier],
            cancellationToken);

    /// <summary>Gets new tokens with a refresh token at the token endpoint.</summary>
    public Task<McpOAuthTokenResponse> RefreshAsync(
        string tokenEndpoint,
        string clientId,
        string? clientSecret,
        string authMethod,
        string refreshToken,
        string resource,
        CancellationToken cancellationToken)
        => SendAsync(
            tokenEndpoint,
            clientId,
            clientSecret,
            authMethod,
            [
                new("grant_type", "refresh_token"),
                new("refresh_token", refreshToken),
                new("resource", resource)
            ],
            redactions: [refreshToken],
            cancellationToken);

    /// <summary>Best effort revocation (RFC 7009). Never throws; returns whether the server accepted it.</summary>
    public async Task<bool> TryRevokeAsync(
        string revocationEndpoint,
        string clientId,
        string? clientSecret,
        string authMethod,
        string token,
        string tokenTypeHint,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = http.Policy.ValidateEndpoint(revocationEndpoint);
            var form = new List<KeyValuePair<string, string>> { new("token", token), new("token_type_hint", tokenTypeHint) };
            (string, string)? basic = null;
            if (clientSecret is not null && authMethod == "client_secret_basic")
            {
                basic = (clientId, clientSecret);
            }
            else
            {
                form.Add(new("client_id", clientId));
                if (clientSecret is not null)
                {
                    form.Add(new("client_secret", clientSecret));
                }
            }

            var response = await http.PostFormAsync(uri, form, basic, cancellationToken).ConfigureAwait(false);
            return response.IsSuccess;
        }
        catch (Exception exception) when (exception is McpOAuthException or McpEndpointRejectedException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<McpOAuthTokenResponse> SendAsync(
        string tokenEndpoint,
        string clientId,
        string? clientSecret,
        string authMethod,
        List<KeyValuePair<string, string>> form,
        string[] redactions,
        CancellationToken cancellationToken)
    {
        Uri uri;
        try
        {
            uri = http.Policy.ValidateEndpoint(tokenEndpoint);
        }
        catch (McpEndpointRejectedException exception)
        {
            throw new McpOAuthTokenException("invalid_request", exception.Message, isTransient: false);
        }

        (string, string)? basic = null;
        if (clientSecret is not null && authMethod == "client_secret_basic")
        {
            basic = (clientId, clientSecret);
        }
        else
        {
            form.Add(new("client_id", clientId));
            if (clientSecret is not null)
            {
                form.Add(new("client_secret", clientSecret));
            }
        }

        string[] allRedactions = clientSecret is null ? redactions : [.. redactions, clientSecret];
        McpOAuthHttpResponse response;
        try
        {
            response = await http.PostFormAsync(uri, form, basic, cancellationToken).ConfigureAwait(false);
        }
        catch (McpOAuthException exception)
        {
            throw new McpOAuthTokenException("temporarily_unavailable", OutboundHttp.SafeText(exception.Message, allRedactions), isTransient: true);
        }

        if (!response.IsSuccess)
        {
            var transient = response.Status >= 500 || response.Status == 429;
            var error = response.Json?["error"] is JsonValue value && value.TryGetValue<string>(out var text) && ErrorCodePattern().IsMatch(text)
                ? text
                : transient ? "temporarily_unavailable" : "invalid_request";
            var description = response.Json?["error_description"] is JsonValue d && d.TryGetValue<string>(out var raw)
                ? OutboundHttp.SafeText(raw, allRedactions)
                : null;
            if (description is { Length: > 200 })
            {
                description = description[..200];
            }

            throw new McpOAuthTokenException(
                error,
                $"The authorization server refused the token request ({error}, HTTP {response.Status})." + (string.IsNullOrWhiteSpace(description) ? string.Empty : " " + description),
                transient);
        }

        return Parse(response.Json);
    }

    private static McpOAuthTokenResponse Parse(JsonObject? json)
    {
        if (json?["access_token"] is not JsonValue access || !access.TryGetValue<string>(out var accessToken) || string.IsNullOrWhiteSpace(accessToken))
        {
            throw new McpOAuthTokenException("invalid_response", "The authorization server answered without an access token.", isTransient: false);
        }

        var type = json["token_type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText) ? typeText : null;
        if (!string.Equals(type, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new McpOAuthTokenException("invalid_response", "The authorization server issued a token that is not a Bearer token.", isTransient: false);
        }

        if (accessToken.Any(char.IsControl) || accessToken.Contains(' '))
        {
            throw new McpOAuthTokenException("invalid_response", "The authorization server issued an access token that cannot be sent in a header.", isTransient: false);
        }

        int? expires = null;
        if (json["expires_in"] is JsonValue expiresValue)
        {
            if (expiresValue.TryGetValue<long>(out var seconds))
            {
                expires = (int)Math.Clamp(seconds, 0, int.MaxValue);
            }
            else if (expiresValue.TryGetValue<string>(out var asText) && long.TryParse(asText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                expires = (int)Math.Clamp(parsed, 0, int.MaxValue);
            }
        }

        var refresh = json["refresh_token"] is JsonValue refreshValue && refreshValue.TryGetValue<string>(out var refreshToken) && !string.IsNullOrWhiteSpace(refreshToken)
            ? refreshToken
            : null;
        var scope = json["scope"] is JsonValue scopeValue && scopeValue.TryGetValue<string>(out var scopeText) ? scopeText : null;
        return new McpOAuthTokenResponse(accessToken, refresh, expires, scope);
    }
}
