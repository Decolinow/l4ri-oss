using Lari.AI.Api.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class FrontendOriginTests
{
    [Theory]
    [InlineData(null, "http://localhost:3000")]
    [InlineData("", "http://localhost:3000")]
    [InlineData("https://app.example.test/", "https://app.example.test")]
    public void ResolveUsesConfiguredValueOrTheSharedDefault(string? configured, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:BaseUrl"] = configured })
            .Build();

        Assert.Equal(expected, FrontendOrigin.Resolve(configuration));
    }
}
