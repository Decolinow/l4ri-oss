using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ElevenLabs.Speech;
using Lari.AI.Providers.ElevenLabs.VoiceDesign;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests;

/// <summary>A missing or blank ApiKey is a LariException (InvalidRequest) that names the parameter, for the speech and voice design factories.</summary>
public sealed class ElevenLabsFactoryRequiredParameterTests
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

        var r0 = Assert.Throws<LariException>(() => new ElevenLabsSpeechSynthesisClientFactory(new NoHttpClientFactory()).CreateClient("elevenlabs-media", config));
        var r1 = Assert.Throws<LariException>(() => new ElevenLabsVoiceDesignClientFactory(new NoHttpClientFactory()).CreateClient("elevenlabs-media", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ApiKey'", r0.Message);
        Assert.Equal(LariErrorCategory.InvalidRequest, r1.Category);
        Assert.Contains("'ApiKey'", r1.Message);
    }
}
