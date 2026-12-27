using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>A personal access token signs a request in through the bearer scheme with its own limited permissions, and cannot do what needs a session.</summary>
public sealed class PersonalTokenAuthenticationTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string Tenant = "acme";

    private static async Task<(ServiceProvider Provider, UserAccessProfile User)> CreateAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariInMemoryCorePersistenceStores();
        services.AddLariCoreAuthentication(new ConfigurationBuilder().Build());
        services.AddLariPersonalAccessTokens();
        var provider = services.BuildServiceProvider();
        var user = await provider.GetRequiredService<ILariAuthenticationService>()
            .RegisterAsync(new RegisterUserCommand(Tenant, "ana@example.com", "Ana", "a-long-password", [LariRoles.Administrator]), cancellationToken: Ct);
        return (provider, user);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(IServiceProvider provider, string? bearer)
    {
        // One scope per request, like the host: the handler provider keeps the handler of the first request it sees.
        using var scope = provider.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (bearer is not null)
        {
            context.Request.Headers.Authorization = "Bearer " + bearer;
        }

        return await context.AuthenticateAsync("LariBearer");
    }

    [Fact]
    public async Task ATokenAuthenticatesWithOnlyItsPermissions_AndIsMarkedAsAToken()
    {
        var (provider, user) = await CreateAsync();
        using var _ = provider;
        var tokens = provider.GetRequiredService<PersonalAccessTokenService>();
        Assert.Contains(LariPermissions.UsageRead, user.Permissions);
        var created = (await tokens.CreateAsync(Tenant, user.UserId, "ci", [LariPermissions.UsageRead], null, Ct)).Created!;

        var result = await AuthenticateAsync(provider, created.Value);

        Assert.True(result.Succeeded);
        var principal = result.Principal!;
        Assert.Equal([LariPermissions.UsageRead], principal.FindAll(LariClaimTypes.Permission).Select(c => c.Value).ToArray());
        Assert.Empty(principal.FindAll(ClaimTypes.Role));
        Assert.Equal(user.UserId, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal(Tenant, principal.FindFirstValue(LariClaimTypes.TenantId));
        Assert.Equal(LariClaimTypes.AuthMethodPersonalToken, principal.FindFirstValue(LariClaimTypes.AuthMethod));
        Assert.Equal(created.Token.Id.ToString(), principal.FindFirstValue(LariClaimTypes.TokenId));
    }

    [Fact]
    public async Task ARevokedOrUnknownTokenFails_AndASessionTokenStillWorks()
    {
        var (provider, user) = await CreateAsync();
        using var _ = provider;
        var tokens = provider.GetRequiredService<PersonalAccessTokenService>();
        var created = (await tokens.CreateAsync(Tenant, user.UserId, "ci", [LariPermissions.UsageRead], null, Ct)).Created!;
        await tokens.RevokeAsync(Tenant, created.Token.Id, user.UserId, false, Ct);
        var session = await provider.GetRequiredService<ILariAuthenticationService>().IssueSessionAsync(Tenant, user.UserId, Ct);

        Assert.False((await AuthenticateAsync(provider, created.Value)).Succeeded);
        Assert.False((await AuthenticateAsync(provider, "lpt_" + new string('x', 43))).Succeeded);
        var sessionResult = await AuthenticateAsync(provider, session!.AccessToken);
        Assert.True(sessionResult.Succeeded);
        Assert.Null(sessionResult.Principal!.FindFirstValue(LariClaimTypes.AuthMethod));
        Assert.True((await AuthenticateAsync(provider, null)).None);
    }

    [Fact]
    public async Task TheTokenEndpointsAndTheAccountRoutesRefuseARequestMadeWithAToken()
    {
        var tokenRequest = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken)], "LariBearer"));
        var session = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], "LariBearer"));

        Assert.Equal(StatusCodes.Status403Forbidden, ((ObjectResult)(await Filter(tokenRequest))!).StatusCode);
        Assert.Null(await Filter(session));
        Assert.Contains(typeof(PersonalAccessTokensController).GetCustomAttributes(typeof(DenyPersonalTokenAttribute), true), a => a is DenyPersonalTokenAttribute);
        Assert.Contains(typeof(AuthController).GetCustomAttributes(typeof(DenyPersonalTokenAttribute), true), a => a is DenyPersonalTokenAttribute);
    }

    [Fact]
    public void A_personal_token_cannot_issue_a_password_reset_token()
    {
        // The reset token sets a new password, also the issuer's own: with it a leaked token would take the account over.
        var action = typeof(AdminController).GetMethod(nameof(AdminController.IssuePasswordReset))!;

        Assert.NotEmpty(action.GetCustomAttributes(typeof(DenyPersonalTokenAttribute), true));
    }

    private static async Task<IActionResult?> Filter(ClaimsPrincipal principal)
    {
        var http = new DefaultHttpContext { User = principal };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
        await new DenyPersonalTokenAttribute().OnAuthorizationAsync(context);
        return context.Result;
    }
}
