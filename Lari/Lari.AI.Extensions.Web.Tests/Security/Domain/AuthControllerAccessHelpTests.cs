using Lari.AI.Api.Controllers;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>GET /api/auth/access-help names only people who can be asked: test and throwaway accounts are left out.</summary>
public sealed class AuthControllerAccessHelpTests
{
    [Theory]
    [InlineData("Disposable admin 6msqf0", true)]
    [InlineData("Eval UI Tester", true)]
    [InlineData("TESTE D tela", true)]
    [InlineData("QA admin", true)]
    [InlineData("Admin", false)]
    [InlineData("Evalina Costa", false)]
    [InlineData("Aqa Lima", false)]
    public void IsTestAccountName_follows_the_test_data_rule(string name, bool expected) =>
        Assert.Equal(expected, AuthController.IsTestAccountName(name));
}
