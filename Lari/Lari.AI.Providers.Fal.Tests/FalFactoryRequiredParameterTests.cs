using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Fal.Media;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests;

/// <summary>A missing or blank ApiKey is a LariException (InvalidRequest) that names the parameter.</summary>
public sealed class FalFactoryRequiredParameterTests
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

        var r0 = Assert.Throws<LariException>(() => new FalImageToVideoGenerationClientFactory(new NoHttpClientFactory()).CreateClient("fal-media", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ApiKey'", r0.Message);
    }
}
