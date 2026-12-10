using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Media;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests;

/// <summary>A missing ApiKey or an invalid parameter is a LariException (InvalidRequest) that names the parameter and does not echo its value.</summary>
public sealed class GeminiFactoryConfigurationErrorTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public void AMissingApiKey_ThrowsALariExceptionThatNamesIt()
    {
        var error = Assert.Throws<LariException>(() => new GeminiImageClientFactory(new NoHttpClientFactory())
            .CreateClient("google-gemini-media", new Dictionary<string, string>()));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("'ApiKey'", error.Message);
    }

    [Fact]
    public void AnInvalidParameter_ThrowsALariExceptionThatDoesNotEchoTheValue()
    {
        var error = Assert.Throws<LariException>(() => new GeminiVideoClientFactory(new NoHttpClientFactory())
            .CreateClient("google-gemini-media", new Dictionary<string, string> { ["ApiKey"] = "k", ["ImageApi"] = "legacy-secret-value" }));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("ImageApi", error.Message);
        Assert.DoesNotContain("legacy-secret-value", error.Message);
    }
}
