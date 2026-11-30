using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Security;

/// <summary>
/// Registers the external (social) sign-in providers, Google and GitHub, as OAuth schemes that sign into a short-lived
/// external cookie. A provider is registered only when its <c>Authentication:{Provider}:ClientId</c> and
/// <c>Authentication:{Provider}:ClientSecret</c> configuration values are both non-blank.
/// </summary>
public static class LariExternalAuthentication
{
    /// <summary>Cookie scheme (<c>LariExternal</c>) that holds the provider identity between the provider callback and the LARI sign-in completion. The cookie is <c>Lari.External</c>, HTTP-only, <c>SameSite=Lax</c> and expires after 10 minutes.</summary>
    public const string ExternalCookieScheme = "LariExternal";
    /// <summary>Authentication scheme name (<c>Google</c>) of the Google provider; the callback path is <c>/signin-google</c>.</summary>
    public const string GoogleScheme = "Google";
    /// <summary>Authentication scheme name (<c>GitHub</c>) of the GitHub provider; the callback path is <c>/signin-github</c>.</summary>
    public const string GitHubScheme = "GitHub";

    /// <summary>
    /// Adds the external cookie scheme and, for each configured provider, an OAuth scheme with PKCE. Google requests the
    /// <c>openid</c>, <c>profile</c> and <c>email</c> scopes and only maps the email when Google reports it verified; GitHub requests
    /// <c>read:user</c> and <c>user:email</c> and maps the primary verified address (or any verified one) from the emails API. A remote
    /// failure redirects to <c>Frontend:BaseUrl</c> with an <c>oauthError</c> query parameter.
    /// </summary>
    /// <param name="builder">The authentication builder to extend.</param>
    /// <param name="configuration">Source of the <c>Authentication:Google</c> and <c>Authentication:GitHub</c> client credentials and of <c>Frontend:BaseUrl</c> (default <c>http://localhost:3000</c>).</param>
    /// <returns>The same <paramref name="builder"/>.</returns>
    public static AuthenticationBuilder AddLariExternalProviders(
        this AuthenticationBuilder builder,
        IConfiguration configuration)
    {
        builder.AddCookie(
            ExternalCookieScheme,
            options =>
            {
                options.Cookie.Name = "Lari.External";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
            });

        var googleClientId = configuration["Authentication:Google:ClientId"];
        var googleClientSecret = configuration["Authentication:Google:ClientSecret"];
        if (!string.IsNullOrWhiteSpace(googleClientId)
            && !string.IsNullOrWhiteSpace(googleClientSecret))
        {
            builder.AddOAuth(
                GoogleScheme,
                options =>
                {
                    options.SignInScheme = ExternalCookieScheme;
                    options.ClientId = googleClientId;
                    options.ClientSecret = googleClientSecret;
                    options.CallbackPath = "/signin-google";
                    options.AuthorizationEndpoint =
                        "https://accounts.google.com/o/oauth2/v2/auth";
                    options.TokenEndpoint = "https://oauth2.googleapis.com/token";
                    options.UserInformationEndpoint =
                        "https://openidconnect.googleapis.com/v1/userinfo";
                    options.UsePkce = true;
                    options.Scope.Clear();
                    options.Scope.Add("openid");
                    options.Scope.Add("profile");
                    options.Scope.Add("email");
                    options.Events = CreateEvents(
                        configuration,
                        async context =>
                        {
                            using var document = await GetUserAsync(context);
                            var user = document.RootElement;
                            if (!user.TryGetProperty("sub", out var subject))
                            {
                                return;
                            }

                            context.Identity?.AddClaim(
                                new Claim(ClaimTypes.NameIdentifier, subject.GetString()!));
                            if (user.TryGetProperty("email_verified", out var verified)
                                && verified.ValueKind == JsonValueKind.True
                                && user.TryGetProperty("email", out var email))
                            {
                                context.Identity?.AddClaim(
                                    new Claim(ClaimTypes.Email, email.GetString()!));
                            }
                            AddClaim(context, ClaimTypes.Name, user, "name");
                        });
                });
        }

        var gitHubClientId = configuration["Authentication:GitHub:ClientId"];
        var gitHubClientSecret = configuration["Authentication:GitHub:ClientSecret"];
        if (!string.IsNullOrWhiteSpace(gitHubClientId)
            && !string.IsNullOrWhiteSpace(gitHubClientSecret))
        {
            builder.AddOAuth(
                GitHubScheme,
                options =>
                {
                    options.SignInScheme = ExternalCookieScheme;
                    options.ClientId = gitHubClientId;
                    options.ClientSecret = gitHubClientSecret;
                    options.CallbackPath = "/signin-github";
                    options.AuthorizationEndpoint =
                        "https://github.com/login/oauth/authorize";
                    options.TokenEndpoint =
                        "https://github.com/login/oauth/access_token";
                    options.UserInformationEndpoint = "https://api.github.com/user";
                    options.UsePkce = true;
                    options.Scope.Clear();
                    options.Scope.Add("read:user");
                    options.Scope.Add("user:email");
                    options.Events = CreateEvents(
                        configuration,
                        async context =>
                        {
                            using var document = await GetUserAsync(
                                context,
                                addGitHubHeaders: true);
                            var user = document.RootElement;
                            if (!user.TryGetProperty("id", out var subject))
                            {
                                return;
                            }

                            context.Identity?.AddClaim(
                                new Claim(
                                    ClaimTypes.NameIdentifier,
                                    subject.GetInt64().ToString()));
                            AddClaim(context, "lari:external_username", user, "login");
                            AddClaim(context, ClaimTypes.Name, user, "name", "login");

                            var email = await GetVerifiedGitHubEmailAsync(context);
                            if (email is not null)
                            {
                                context.Identity?.AddClaim(new Claim(ClaimTypes.Email, email));
                            }
                        });
                });
        }

        return builder;
    }

    /// <summary>Whether <c>Authentication:{provider}:ClientId</c> and <c>Authentication:{provider}:ClientSecret</c> are both set to non-blank values.</summary>
    /// <param name="configuration">The configuration to read.</param>
    /// <param name="provider">Provider section name, for example <c>Google</c> or <c>GitHub</c>.</param>
    public static bool IsConfigured(IConfiguration configuration, string provider)
        => !string.IsNullOrWhiteSpace(
                configuration[$"Authentication:{provider}:ClientId"])
            && !string.IsNullOrWhiteSpace(
                configuration[$"Authentication:{provider}:ClientSecret"]);

    private static OAuthEvents CreateEvents(
        IConfiguration configuration,
        Func<OAuthCreatingTicketContext, Task> createTicket)
        => new()
        {
            OnCreatingTicket = createTicket,
            OnRemoteFailure = context =>
            {
                context.HandleResponse();
                var frontendUrl = FrontendOrigin.Resolve(configuration);
                var message = Uri.EscapeDataString(
                    context.Failure?.Message ?? "External authentication failed.");
                context.Response.Redirect($"{frontendUrl}?oauthError={message}");
                return Task.CompletedTask;
            }
        };

    private static async Task<JsonDocument> GetUserAsync(
        OAuthCreatingTicketContext context,
        bool addGitHubHeaders = false)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            context.Options.UserInformationEndpoint);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        if (addGitHubHeaders)
        {
            AddGitHubHeaders(request);
        }

        using var response = await context.Backchannel.SendAsync(
            request,
            context.HttpContext.RequestAborted);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(
                context.HttpContext.RequestAborted));
    }

    private static async Task<string?> GetVerifiedGitHubEmailAsync(
        OAuthCreatingTicketContext context)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.github.com/user/emails");
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        AddGitHubHeaders(request);

        using var response = await context.Backchannel.SendAsync(
            request,
            context.HttpContext.RequestAborted);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(
                context.HttpContext.RequestAborted));

        var verified = document.RootElement
            .EnumerateArray()
            .Where(value =>
                value.TryGetProperty("verified", out var isVerified)
                && isVerified.ValueKind == JsonValueKind.True)
            .OrderByDescending(value =>
                value.TryGetProperty("primary", out var primary)
                && primary.ValueKind == JsonValueKind.True)
            .FirstOrDefault();
        return verified.ValueKind == JsonValueKind.Undefined
            ? null
            : verified.GetProperty("email").GetString();
    }

    private static void AddGitHubHeaders(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd("LARI/1.0");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    private static void AddClaim(
        OAuthCreatingTicketContext context,
        string claimType,
        JsonElement user,
        params string[] properties)
    {
        foreach (var property in properties)
        {
            if (user.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()))
            {
                context.Identity?.AddClaim(new Claim(claimType, value.GetString()!));
                return;
            }
        }
    }
}
