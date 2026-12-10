using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Providers.OpenAI.Speech;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

/// <summary>A missing or blank ApiKey is a LariException (InvalidRequest) that names the parameter, for the image and speech factories.</summary>
public sealed class OpenAIFactoryRequiredParameterTests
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

        var r0 = Assert.Throws<LariException>(() => new OpenAIImageGenerationClientFactory(new NoHttpClientFactory()).CreateClient("openai-media", config));
        var r1 = Assert.Throws<LariException>(() => new OpenAISpeechSynthesisClientFactory(new NoHttpClientFactory()).CreateClient("openai-speech", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ApiKey'", r0.Message);
        Assert.Equal(LariErrorCategory.InvalidRequest, r1.Category);
        Assert.Contains("'ApiKey'", r1.Message);
    }
}
