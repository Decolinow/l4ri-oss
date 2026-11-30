using Lari.AI.Providers.GoogleGemini.Wire;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class Mp4ProbeTests
{
    [Fact]
    public void ReportsAnAudioTrackAndTheDuration()
    {
        var info = Mp4Probe.Read(Mp4(audio: true, duration: 8000));

        Assert.True(info.HasAudioTrack);
        Assert.Equal(8.0, info.DurationSeconds);
    }

    [Fact]
    public void ReportsNoAudioForAVideoOnlyFile()
    {
        var info = Mp4Probe.Read(Mp4(audio: false, timescale: 24, duration: 120));

        Assert.False(info.HasAudioTrack);
        Assert.Equal(5.0, info.DurationSeconds);
    }

    [Fact]
    public void AnAudioOnlyFileHasAnAudioTrack()
    {
        Assert.True(Mp4Probe.Read(Mp4(audio: true, video: false)).HasAudioTrack);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(20)]
    public void ATruncatedOrUnstructuredFileIsUnknownNotFalse(int length)
    {
        var file = Mp4(audio: true).Take(length).ToArray();

        var info = Mp4Probe.Read(file);

        Assert.Null(info.HasAudioTrack);
    }

    [Fact]
    public void GarbageAndAHostileBoxSizeAreHandledWithoutThrowing()
    {
        var garbage = new byte[256];
        new Random(7).NextBytes(garbage);
        byte[] hostile = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 1, 2, 3, 4];

        Assert.Null(Mp4Probe.Read(garbage).HasAudioTrack);
        Assert.Null(Mp4Probe.Read(hostile).HasAudioTrack);
    }
}
