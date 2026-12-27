using System.Text;
using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Extensions.Web.RateLimiting;
using Lari.AI.Runtime.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.OAuthServer;

/// <summary>
/// The public OAuth 2.0 authorization server used to link a voice skill to an account: authorization code with PKCE (S256), a sign-in that
/// requires the second factor, refresh with rotation, and revocation. Every route answers 404 until the server is turned on.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("oauth/alexa")]
public sealed class AlexaOAuthController : ControllerBase
{
    internal const string BrowserCookie = "__Host-lari-oauth";

    private const int BodyLimitBytes = 16 * 1024;
    private const int MaxStateLength = 1024;

    private OAuthServerService? Server
        => HttpContext.RequestServices.GetService<OAuthServerService>() is { Enabled: true } server ? server : null;

    private bool Portuguese => Request.Headers.AcceptLanguage.ToString().StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    private string Text(string portuguese, string english) => Portuguese ? portuguese : english;

    /// <summary>Shows the sign-in page. Errors are sent to the redirect URI only after it matched one saved for the client.</summary>
    [HttpGet("authorize")]
    public async Task<IActionResult> Authorize(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        if (!await AcquireAsync("page"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var query = Request.Query;
        var client = Single(query["client_id"]) is { } clientId ? await server.FindClientAsync(clientId, cancellationToken) : null;
        var redirectUri = Single(query["redirect_uri"]);
        if (client is null || !server.IsRegisteredRedirect(client, redirectUri))
        {
            return Html(OAuthPages.Message(Portuguese, Text(
                "Este pedido de vínculo não é válido. Confira a configuração da skill.",
                "This linking request is not valid. Check the skill configuration.")), StatusCodes.Status400BadRequest);
        }

        var state = Single(query["state"]);
        if (query["state"].Count > 1 || state is { Length: > MaxStateLength } || state?.Any(char.IsControl) == true)
        {
            return ErrorRedirect(redirectUri!, "invalid_request", state: null);
        }

        if (Single(query["response_type"]) != "code")
        {
            return ErrorRedirect(redirectUri!, "unsupported_response_type", state);
        }

        if (Single(query["scope"]) != LariOAuthServerOptions.HomeVoiceScope)
        {
            return ErrorRedirect(redirectUri!, "invalid_scope", state);
        }

        var challenge = Single(query["code_challenge"]);
        if (Single(query["code_challenge_method"]) != "S256" || !OAuthServerService.IsCodeChallenge(challenge))
        {
            return ErrorRedirect(redirectUri!, "invalid_request", state);
        }

        var browser = PasswordAuthenticationService.CreateOpaqueToken();
        var transaction = new AuthorizeTransaction(
            new AuthorizeRequest(client.ClientId, redirectUri!, state, LariOAuthServerOptions.HomeVoiceScope, challenge!),
            client.TenantId,
            OAuthServerService.Hash(browser),
            SignInStage.Password,
            MfaChallenge: null,
            UserId: null,
            Failures: 0,
            DateTimeOffset.UtcNow.Add(OAuthServerService.TransactionLifetime));
        var id = await server.SaveTransactionAsync(transaction, cancellationToken);
        Response.Cookies.Append(BrowserCookie, browser, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = OAuthServerService.TransactionLifetime,
            IsEssential = true
        });
        return Html(OAuthPages.SignIn(Portuguese, id, null), redirectUri: redirectUri);
    }

    /// <summary>Takes one step of the page: password, second factor, then consent or cancel.</summary>
    [HttpPost("authorize")]
    [RequestSizeLimit(BodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> Submit(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        var form = await ReadFormAsync(cancellationToken);
        var transaction = form is null
            ? null
            : await server.TakeTransactionAsync(Single(form["transaction"]), Request.Cookies[BrowserCookie], cancellationToken);
        var client = transaction is null ? null : await server.FindClientAsync(transaction.Request.ClientId, cancellationToken);
        if (form is null || transaction is null || client is null || !server.IsRegisteredRedirect(client, transaction.Request.RedirectUri))
        {
            return Expired();
        }

        var redirectUri = transaction.Request.RedirectUri;
        var action = Single(form["action"]);
        if (action == "deny")
        {
            await server.RecordDeniedAsync(transaction, "Account linking was cancelled.", cancellationToken);
            Response.Cookies.Delete(BrowserCookie, new CookieOptions { Secure = true, Path = "/" });
            return ErrorRedirect(redirectUri, "access_denied", transaction.Request.State);
        }

        switch (transaction.Stage, action)
        {
            case (SignInStage.Password, "signin"):
                return await SignInAsync(server, transaction, form, cancellationToken);
            case (SignInStage.SecondFactor, "code"):
                return await SecondFactorAsync(server, transaction, form, cancellationToken);
            case (SignInStage.Consent, "approve"):
                if (await server.IssueCodeAsync(transaction, cancellationToken) is not { } code)
                {
                    return Expired();
                }

                Response.Cookies.Delete(BrowserCookie, new CookieOptions { Secure = true, Path = "/" });
                return RedirectBack(redirectUri, new Dictionary<string, string?> { ["code"] = code, ["state"] = transaction.Request.State });
            default:
                return Expired();
        }
    }

    /// <summary>Exchanges a code (with its PKCE verifier) or a refresh token for tokens. The client authenticates with its secret.</summary>
    [HttpPost("token")]
    [RequestSizeLimit(BodyLimitBytes)]
    public async Task<IActionResult> Token(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        var (client, form, refusal) = await AuthenticateRequestAsync(server, cancellationToken);
        if (refusal is not null)
        {
            return refusal;
        }

        TokenResponse? tokens;
        switch (Single(form!["grant_type"]))
        {
            case "authorization_code":
                tokens = await server.ExchangeCodeAsync(
                    client!, Single(form["code"]), Single(form["redirect_uri"]), Single(form["code_verifier"]), cancellationToken);
                break;
            case "refresh_token":
                tokens = await server.RefreshAsync(client!, Single(form["refresh_token"]), cancellationToken);
                break;
            default:
                return OAuthError("unsupported_grant_type");
        }

        return tokens is null
            ? OAuthError("invalid_grant")
            : Ok(new Dictionary<string, object>
            {
                ["access_token"] = tokens.AccessToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = tokens.ExpiresIn,
                ["refresh_token"] = tokens.RefreshToken,
                ["scope"] = tokens.Scope
            });
    }

    /// <summary>Revokes the link a token of this client belongs to. An unknown token is answered like a revoked one.</summary>
    [HttpPost("revoke")]
    [RequestSizeLimit(BodyLimitBytes)]
    public async Task<IActionResult> Revoke(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        var (client, form, refusal) = await AuthenticateRequestAsync(server, cancellationToken);
        if (refusal is not null)
        {
            return refusal;
        }

        await server.RevokeTokenAsync(client!, Single(form!["token"]), cancellationToken);
        return Ok();
    }

    private async Task<IActionResult> SignInAsync(
        OAuthServerService server, AuthorizeTransaction transaction, IFormCollection form, CancellationToken cancellationToken)
    {
        var identifier = Single(form["identifier"]) ?? string.Empty;
        var password = Single(form["password"]) ?? string.Empty;
        if (identifier.Length > 256 || password.Length > 256)
        {
            return Expired();
        }

        // The same per-account limit as the console sign-in, and the same counter.
        if (HttpContext.RequestServices.GetService<LariLoginIdentifierLimiter>() is { } limiter)
        {
            using var lease = await limiter.AcquireAsync(transaction.TenantId, identifier, cancellationToken);
            if (!lease.IsAcquired)
            {
                return Html(OAuthPages.Message(Portuguese, Text(
                    "Muitas tentativas. Tente de novo mais tarde.", "Too many sign-in attempts. Try again later.")),
                    StatusCodes.Status429TooManyRequests);
            }
        }

        var (accepted, challenge) = await server.CheckPasswordAsync(transaction.TenantId, identifier, password, cancellationToken);
        if (!accepted)
        {
            var retry = await server.SaveTransactionAsync(transaction, cancellationToken);
            return Html(OAuthPages.SignIn(Portuguese, retry, Text("E-mail ou senha incorretos.", "Wrong email or password.")),
                redirectUri: transaction.Request.RedirectUri);
        }

        if (challenge is null)
        {
            await server.RecordDeniedAsync(transaction, "Account linking needs two-step verification.", cancellationToken);
            return Html(OAuthPages.Message(Portuguese, Text(
                "Ative a verificação em duas etapas na sua conta e tente vincular de novo.",
                "Turn on two-step verification in your account, then link again.")), StatusCodes.Status403Forbidden);
        }

        var next = await server.SaveTransactionAsync(
            transaction with { Stage = SignInStage.SecondFactor, MfaChallenge = challenge }, cancellationToken);
        return Html(OAuthPages.SecondFactor(Portuguese, next, null), redirectUri: transaction.Request.RedirectUri);
    }

    private async Task<IActionResult> SecondFactorAsync(
        OAuthServerService server, AuthorizeTransaction transaction, IFormCollection form, CancellationToken cancellationToken)
    {
        var code = Single(form["code"]) ?? string.Empty;
        var userId = code.Length is > 0 and <= 64
            ? await server.CheckSecondFactorAsync(transaction.TenantId, transaction.MfaChallenge!, code, cancellationToken)
            : null;
        if (userId is null)
        {
            var failures = transaction.Failures + 1;
            if (failures >= OAuthServerService.MaxSecondFactorFailures)
            {
                await server.RecordDeniedAsync(transaction, "Too many wrong two-step codes.", cancellationToken);
                return Expired();
            }

            var retry = await server.SaveTransactionAsync(transaction with { Failures = failures }, cancellationToken);
            return Html(OAuthPages.SecondFactor(Portuguese, retry, Text("Código não aceito.", "The code was not accepted.")),
                redirectUri: transaction.Request.RedirectUri);
        }

        if (await server.ConfirmUserAsync(transaction, userId, cancellationToken) is not { } confirmed)
        {
            return Expired();
        }

        var next = await server.SaveTransactionAsync(confirmed, cancellationToken);
        return Html(OAuthPages.Consent(Portuguese, next), redirectUri: transaction.Request.RedirectUri);
    }

    // Client credentials from the Basic header or from the form, never both.
    private async Task<(OAuthLinkClient? Client, IFormCollection? Form, IActionResult? Refusal)> AuthenticateRequestAsync(
        OAuthServerService server, CancellationToken cancellationToken)
    {
        NoStore();
        if (!await AcquireAsync("token"))
        {
            return (null, null, StatusCode(StatusCodes.Status429TooManyRequests));
        }

        if (await ReadFormAsync(cancellationToken) is not { } form)
        {
            return (null, null, OAuthError("invalid_request"));
        }

        var clientId = Single(form["client_id"]);
        var secret = Single(form["client_secret"]);
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.Length > 0)
        {
            if (secret is not null || !TryReadBasic(authorization, out var headerId, out var headerSecret)
                || (clientId is not null && clientId != headerId))
            {
                return (null, null, OAuthError("invalid_request"));
            }

            (clientId, secret) = (headerId, headerSecret);
        }

        if (await server.AuthenticateClientAsync(clientId, secret, cancellationToken) is not { } client)
        {
            Response.Headers.WWWAuthenticate = "Basic realm=\"oauth\"";
            return (null, null, StatusCode(StatusCodes.Status401Unauthorized, new { error = "invalid_client" }));
        }

        return (client, form, null);
    }

    private static bool TryReadBasic(string header, out string clientId, out string secret)
    {
        clientId = secret = string.Empty;
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || header.Length > 1024)
        {
            return false;
        }

        var bytes = new byte[header.Length];
        if (!Convert.TryFromBase64String(header[6..].Trim(), bytes, out var written))
        {
            return false;
        }

        var parts = Encoding.UTF8.GetString(bytes, 0, written).Split(':', 2);
        if (parts.Length != 2)
        {
            return false;
        }

        clientId = Uri.UnescapeDataString(parts[0]);
        secret = Uri.UnescapeDataString(parts[1]);
        return true;
    }

    private async Task<IFormCollection?> ReadFormAsync(CancellationToken cancellationToken)
    {
        if (!Request.HasFormContentType || Request.ContentLength > BodyLimitBytes)
        {
            return null;
        }

        try
        {
            return await Request.ReadFormAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private ValueTask<bool> AcquireAsync(string policy)
        => HttpContext.RequestServices.GetRequiredService<OAuthRequestLimiter>().TryAcquireAsync(policy, HttpContext);

    // A parameter sent twice is treated as not sent.
    private static string? Single(Microsoft.Extensions.Primitives.StringValues values) => values.Count == 1 ? values[0] : null;

    private ObjectResult OAuthError(string error) => StatusCode(StatusCodes.Status400BadRequest, new { error });

    private IActionResult Expired()
        => Html(OAuthPages.Message(Portuguese, Text(
            "Esta página expirou. Comece o vínculo de novo no aplicativo Alexa.",
            "This page has expired. Start linking again in the Alexa app.")), StatusCodes.Status400BadRequest);

    private RedirectResult ErrorRedirect(string redirectUri, string error, string? state)
        => RedirectBack(redirectUri, new Dictionary<string, string?> { ["error"] = error, ["state"] = state });

    // Only ever called with a redirect URI that matched one saved for the client.
    private RedirectResult RedirectBack(string redirectUri, Dictionary<string, string?> parameters)
    {
        NoStore();
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Redirect(QueryHelpers.AddQueryString(redirectUri, parameters.Where(pair => pair.Value is not null)));
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private ContentResult Html(string html, int status = StatusCodes.Status200OK, string? redirectUri = null)
    {
        NoStore();
        // Browsers apply form-action to the redirect that follows a post, so the registered destination is named.
        var destination = redirectUri is null ? string.Empty : " " + new Uri(redirectUri).GetLeftPart(UriPartial.Authority);
        Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'unsafe-inline'; form-action 'self'{destination}; frame-ancestors 'none'; base-uri 'none'";
        Response.Headers.XFrameOptions = "DENY";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return new ContentResult { Content = html, ContentType = "text/html; charset=utf-8", StatusCode = status };
    }
}
