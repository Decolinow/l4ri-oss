using System.Globalization;
using System.Text;

namespace Lari.AI.Core.Generation.Domain;

/// <summary>Writes the segments of a <see cref="TranscriptionResult"/> as SubRip (SRT) or WebVTT subtitles.</summary>
public static class TranscriptionSubtitles
{
    /// <summary>The segments as SubRip: numbered cues with <c>00:00:01,500 --&gt; 00:00:03,000</c> times.</summary>
    /// <param name="segments">The segments, in order. Empty ones are skipped.</param>
    public static string ToSrt(IEnumerable<TranscriptionSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var builder = new StringBuilder();
        var number = 0;
        foreach (var segment in Cues(segments))
        {
            number++;
            builder.Append(number.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(Time(segment.StartSeconds, ',')).Append(" --> ").Append(Time(segment.EndSeconds, ',')).Append('\n')
                .Append(Clean(segment.Text)).Append("\n\n");
        }

        return builder.ToString();
    }

    /// <summary>The segments as WebVTT: a <c>WEBVTT</c> header and cues with <c>00:00:01.500 --&gt; 00:00:03.000</c> times.</summary>
    /// <param name="segments">The segments, in order. Empty ones are skipped.</param>
    public static string ToWebVtt(IEnumerable<TranscriptionSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var builder = new StringBuilder("WEBVTT\n\n");
        foreach (var segment in Cues(segments))
        {
            builder.Append(Time(segment.StartSeconds, '.')).Append(" --> ").Append(Time(segment.EndSeconds, '.')).Append('\n')
                .Append(Clean(segment.Text)).Append("\n\n");
        }

        return builder.ToString();
    }

    private static IEnumerable<TranscriptionSegment> Cues(IEnumerable<TranscriptionSegment> segments)
        => segments.Where(segment => !string.IsNullOrWhiteSpace(segment.Text));

    // A blank line ends a cue and "-->" would start a time line, so neither may survive inside the text.
    private static string Clean(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(line => line.Replace("-->", "->", StringComparison.Ordinal).Trim())
            .Where(line => line.Length > 0);
        return string.Join('\n', lines);
    }

    private static string Time(double seconds, char separator)
    {
        var milliseconds = (long)Math.Round(Math.Max(0, double.IsFinite(seconds) ? seconds : 0) * 1000, MidpointRounding.AwayFromZero);
        var hours = milliseconds / 3_600_000;
        var minutes = milliseconds / 60_000 % 60;
        var secs = milliseconds / 1000 % 60;
        var ms = milliseconds % 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{secs:00}{separator}{ms:000}");
    }
}
