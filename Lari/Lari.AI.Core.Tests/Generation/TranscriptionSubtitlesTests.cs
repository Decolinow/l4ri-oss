using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class TranscriptionSubtitlesTests
{
    private static readonly TranscriptionSegment[] Segments =
    [
        new(0, 1.5, "Hello there."),
        new(1.5, 3661.0045, "Second\nline --> here"),
        new(4000, 4001, "   "),
    ];

    [Fact]
    public void SrtNumbersTheCuesAndUsesACommaForMilliseconds()
    {
        var srt = TranscriptionSubtitles.ToSrt(Segments);

        Assert.Equal(
            "1\n00:00:00,000 --> 00:00:01,500\nHello there.\n\n2\n00:00:01,500 --> 01:01:01,005\nSecond\nline -> here\n\n",
            srt);
    }

    [Fact]
    public void WebVttStartsWithItsHeaderAndUsesADotForMilliseconds()
    {
        var vtt = TranscriptionSubtitles.ToWebVtt(Segments);

        Assert.StartsWith("WEBVTT\n\n00:00:00.000 --> 00:00:01.500\nHello there.\n\n", vtt, StringComparison.Ordinal);
        Assert.Contains("00:00:01.500 --> 01:01:01.005", vtt, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSegmentsGiveAnEmptyBodyAndABlankLineInATextCannotEndACue()
    {
        Assert.Equal(string.Empty, TranscriptionSubtitles.ToSrt([]));
        Assert.Equal("WEBVTT\n\n", TranscriptionSubtitles.ToWebVtt([]));
        var vtt = TranscriptionSubtitles.ToWebVtt([new TranscriptionSegment(1, 2, "one\n\n\ntwo")]);
        Assert.Contains("one\ntwo\n\n", vtt, StringComparison.Ordinal);
    }
}
