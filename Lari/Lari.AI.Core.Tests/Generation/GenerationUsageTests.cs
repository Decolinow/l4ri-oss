using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class GenerationUsageTests
{
    [Fact]
    public void ResultsStayBackwardCompatibleAndDefaultToNoUsage()
    {
        Assert.Null(new GeneratedImage([1], "image/png").Usage);
        Assert.Null(new GeneratedVideo([1], "video/mp4", 5).Usage);
        Assert.Null(new GeneratedTalkingAvatar([1], "video/mp4", 5).Usage);
        Assert.Null(new SpeechSynthesisResult(string.Empty, "audio/mpeg", "p").Usage);
    }

    [Fact]
    public void IsEmptyIsTrueOnlyWhenNothingWasReported()
    {
        Assert.True(new GenerationUsage().IsEmpty);
        Assert.False(new GenerationUsage(Characters: 0).IsEmpty);
        Assert.False(new GenerationUsage(DurationSeconds: 1.5).IsEmpty);
    }

    [Fact]
    public void IsEmptyCountsThinkingTokens()
    {
        Assert.False(new GenerationUsage(ThinkingTokens: 12).IsEmpty);
        Assert.Null(new GeneratedVideo([1], "video/mp4", 5).HasAudioTrack);
        Assert.False(new GeneratedVideo([1], "video/mp4", 5, HasAudioTrack: false).HasAudioTrack);
    }
}
