using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Runway.Video;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

/// <summary>A missing or blank ApiKey is a LariException (InvalidRequest) that names the parameter and never echoes a value.</summary>
public sealed class RunwayFactoryRequiredParameterTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void AMissingOrBlankApiKey_ThrowsALariExceptionThatNamesIt(string? value)
    {
        var config = new Dictionary<string, string>();

        if (value is not null)
        {
            config["ApiKey"] = value;
        }

        var r0 = Assert.Throws<LariException>(() => new RunwayVideoGenerationClientFactory(new NoHttpClientFactory()).CreateClient("runway-media", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ApiKey'", r0.Message);
    }

    [Fact]
    public void ABaseUrlOutsideTheHostPolicy_StaysAnArgumentException()
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret-key", ["BaseUrl"] = "https://evil.example.org" };

        var error = Assert.Throws<ArgumentException>(() => new RunwayVideoGenerationClientFactory(new NoHttpClientFactory()).CreateClient("runway-media", config));

        Assert.DoesNotContain("secret-key", error.Message);
    }
}
