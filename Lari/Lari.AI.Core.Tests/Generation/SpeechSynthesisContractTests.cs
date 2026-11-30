using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class SpeechSynthesisContractTests
{
    [Fact]
    public void OldAndNewConstructionBothCompileAndDefaultTheNewFields()
    {
        var request = new SpeechSynthesisRequest("hi");
        var result = new SpeechSynthesisResult("k", "audio/mpeg", "p");

        Assert.Null(request.ModelId);
        Assert.Null(request.OutputFormat);
        Assert.Null(request.LanguageCode);
        Assert.Null(request.Settings);
        Assert.Null(request.ZeroRetention);
        Assert.Null(result.ModelId);
        Assert.Null(result.Content);
        Assert.Null(result.SourceUri);
        Assert.Null(result.ProviderRequestId);
        Assert.Null(result.DurationSeconds);

        var settings = new Dictionary<string, string> { ["stability"] = "0.5" };
        var fullRequest = new SpeechSynthesisRequest("hi", "v1", "m1", "mp3_44100", "pt", settings, true);
        var fullResult = new SpeechSynthesisResult(
            string.Empty, "audio/mpeg", "p", "m1", [1, 2], "https://cdn.test/a.mp3", "req-1", 3);

        Assert.Equal("v1", fullRequest.VoiceProfileId);
        Assert.Equal("m1", fullRequest.ModelId);
        Assert.Equal("mp3_44100", fullRequest.OutputFormat);
        Assert.Equal("pt", fullRequest.LanguageCode);
        Assert.Same(settings, fullRequest.Settings);
        Assert.True(fullRequest.ZeroRetention);
        Assert.Equal("m1", fullResult.ModelId);
        Assert.Equal(new byte[] { 1, 2 }, fullResult.Content);
        Assert.Equal("https://cdn.test/a.mp3", fullResult.SourceUri);
        Assert.Equal("req-1", fullResult.ProviderRequestId);
        Assert.Equal(3, fullResult.DurationSeconds);
    }
}
