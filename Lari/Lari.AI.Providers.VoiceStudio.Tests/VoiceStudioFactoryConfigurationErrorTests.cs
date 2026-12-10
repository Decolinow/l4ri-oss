using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.VoiceStudio.Speech;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

/// <summary>An unsupported OutputFormat is a LariException (InvalidRequest) that names the parameter.</summary>
public sealed class VoiceStudioFactoryConfigurationErrorTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public void AnUnsupportedOutputFormat_ThrowsALariExceptionThatNamesIt()
    {
        var factory = new VoiceStudioSpeechSynthesisClientFactory(
            new NoHttpClientFactory(),
            Microsoft.Extensions.Options.Options.Create(new Lari.AI.Providers.VoiceStudio.Configuration.VoiceStudioHostPolicy { AllowedBaseHosts = ["voices.example.test"] }));

        var error = Assert.Throws<LariException>(() => factory.CreateClient(
            "voicestudio-media", new Dictionary<string, string> { ["BaseUrl"] = "https://voices.example.test", ["OutputFormat"] = "ogg" }));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("OutputFormat", error.Message);
    }
}
