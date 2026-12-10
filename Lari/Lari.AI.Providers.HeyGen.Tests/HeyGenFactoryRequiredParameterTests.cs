using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.HeyGen.Media;
using Xunit;

namespace Lari.AI.Providers.HeyGen.Tests;

/// <summary>A missing or blank ApiKey is a LariException (InvalidRequest) that names the parameter.</summary>
public sealed class HeyGenFactoryRequiredParameterTests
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

        var r0 = Assert.Throws<LariException>(() => new HeyGenTalkingAvatarClientFactory(new NoHttpClientFactory()).CreateClient("heygen-media", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ApiKey'", r0.Message);
    }
}
