using System.Buffers.Binary;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Voice;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public sealed class FfmpegVoiceAudioConverterTests
{
    private IReadOnlyList<string>? _arguments;

    [Theory]
    [InlineData("audio/webm;codecs=opus", "webm")]
    [InlineData("audio/mp4", "mp4")]
    [InlineData("audio/ogg", "ogg")]
    [InlineData("audio/mpeg", "mp3")]
    [InlineData("audio/wav", "wav")]
    public async Task EveryAcceptedFormatBecomesSixteenKilohertzMonoWave(string contentType, string demuxer)
    {
        var converter = Converter(0, new byte[64_000]);

        var prepared = await converter.ConvertAsync([1, 2, 3], contentType, 100, TestContext.Current.CancellationToken);

        Assert.Equal(2, prepared.DurationSeconds);
        Assert.Equal(64_044, prepared.Wav.Length);
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(prepared.Wav.AsSpan(24)));
        Assert.Equal(demuxer, _arguments![_arguments.ToList().IndexOf("-f") + 1]);
        Assert.Contains("file,pipe", _arguments);
    }

    [Fact]
    public async Task AWaveAlreadyInTheTargetFormatIsNotConvertedAndNotCut()
    {
        var wave = (await Converter(0, new byte[96_000]).ConvertAsync([1], "audio/webm", 100, TestContext.Current.CancellationToken)).Wav;
        _arguments = null;

        var prepared = await Converter(1, []).ConvertAsync(wave, "audio/wav", 1, TestContext.Current.CancellationToken);

        Assert.Same(wave, prepared.Wav);
        Assert.Equal(3, prepared.DurationSeconds);
        Assert.Null(_arguments);
    }

    [Theory]
    [InlineData("video/mp4", 0, VoiceRefusalReason.UnsupportedFormat)]
    [InlineData("audio/webm", 1, VoiceRefusalReason.UnreadableAudio)]
    public async Task WhatCannotBeReadIsRefused(string contentType, int exitCode, VoiceRefusalReason reason)
    {
        var refused = await Assert.ThrowsAsync<VoiceRefusedException>(
            () => Converter(exitCode, []).ConvertAsync([1], contentType, 100, TestContext.Current.CancellationToken));

        Assert.Equal(reason, refused.Reason);
    }

    private FfmpegVoiceAudioConverter Converter(int exitCode, byte[] output)
        => new((arguments, _) =>
        {
            _arguments = arguments;
            return Task.FromResult((exitCode, output));
        });
}
