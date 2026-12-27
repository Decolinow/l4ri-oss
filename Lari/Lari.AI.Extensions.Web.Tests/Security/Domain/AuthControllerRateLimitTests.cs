using System.Reflection;
using Lari.AI.Api.Controllers;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

public sealed class AuthControllerRateLimitTests
{
    [Fact]
    public void EveryActionThatTakesAGuessOrCreatesAnAccountIsRateLimited()
    {
        var unlimited = typeof(AuthController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes<HttpPostAttribute>().Any()
                && (method.GetCustomAttributes<AllowAnonymousAttribute>().Any() || method.Name == nameof(AuthController.DisableMfa)))
            .Where(method => method.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName != LariRateLimitPolicyNames.AuthPolicy)
            .Select(method => method.Name)
            .ToArray();

        Assert.Empty(unlimited);
    }
}
