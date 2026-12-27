using System.Buffers.Binary;
using System.Globalization;

namespace Lari.AI.Core.Generation.Download;

/// <summary>
/// Reads the play length of a generated audio file from its own bytes, without decoding anything: WAV (from the byte rate),
/// MP3 (by walking the frame headers) and raw 16-bit mono PCM (from the sample rate). Other formats have no readable length here.
/// </summary>
public static class AudioDuration
{
    private const int MaxFramesWalked = 400_000;

    /// <summary>
    /// Returns the length in seconds, rounded up to whole seconds (at least 1), or null when the format is not one this reader
    /// understands or the bytes are not valid audio of it.
    /// </summary>
    /// <param name="audio">The audio file.</param>
    /// <param name="contentType">The media type of the file, used only to recognise raw PCM (<c>audio/L16;rate=24000</c>).</param>
    /// <param name="pcmSampleRate">The sample rate of raw 16-bit mono PCM when the content type does not carry one.</param>
    public static int? TryReadSeconds(ReadOnlySpan<byte> audio, string? contentType = null, int? pcmSampleRate = null)
    {
        var seconds = TryReadExactSeconds(audio, contentType, pcmSampleRate);
        return seconds is { } value && value > 0 && double.IsFinite(value)
            ? (int)Math.Max(1, Math.Ceiling(value - 0.0005))
            : null;
    }

    /// <summary>The length in seconds without rounding, or null when it cannot be read.</summary>
    /// <param name="audio">The audio file.</param>
    /// <param name="contentType">The media type of the file, used only to recognise raw PCM.</param>
    /// <param name="pcmSampleRate">The sample rate of raw 16-bit mono PCM when the content type does not carry one.</param>
    public static double? TryReadExactSeconds(ReadOnlySpan<byte> audio, string? contentType = null, int? pcmSampleRate = null)
    {
        if (audio.Length < 4)
        {
            return null;
        }

        if (audio[..4].SequenceEqual("RIFF"u8))
        {
            return ReadWav(audio);
        }

        if (IsPcm(contentType))
        {
            var rate = ReadRate(contentType) ?? pcmSampleRate;
            return rate is > 0 ? audio.Length / (rate.Value * 2.0) : null;
        }

        return ReadMp3(audio);
    }

    private static bool IsPcm(string? contentType)
        => contentType is not null
           && (contentType.StartsWith("audio/L16", StringComparison.OrdinalIgnoreCase)
               || contentType.StartsWith("audio/pcm", StringComparison.OrdinalIgnoreCase));

    private static int? ReadRate(string? contentType)
    {
        if (contentType is null)
        {
            return null;
        }

        foreach (var part in contentType.Split(';').Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2
                && pair[0].Trim().Equals("rate", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(pair[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate)
                && rate > 0)
            {
                return rate;
            }
        }

        return null;
    }

    private static double? ReadWav(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[8..12].SequenceEqual("WAVE"u8))
        {
            return null;
        }

        uint byteRate = 0;
        var position = 12;
        while (position + 8 <= file.Length)
        {
            var id = file.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file[(position + 4)..]);
            var body = position + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= file.Length)
            {
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(file[(body + 8)..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                // A streamed file can leave the size at its maximum or zero; the bytes that are there are the data.
                var available = (ulong)(file.Length - body);
                var length = size == 0 || size > available ? available : size;
                return byteRate > 0 ? length / (double)byteRate : null;
            }

            var next = (long)body + size + (size & 1);
            if (next > file.Length)
            {
                return null;
            }

            position = (int)next;
        }

        return null;
    }

    private static double? ReadMp3(ReadOnlySpan<byte> file)
    {
        var position = 0;
        if (file.Length >= 10 && file[..3].SequenceEqual("ID3"u8))
        {
            var tag = (file[6] & 0x7F) << 21 | (file[7] & 0x7F) << 14 | (file[8] & 0x7F) << 7 | (file[9] & 0x7F);
            position = 10 + tag;
        }

        double seconds = 0;
        var frames = 0;
        while (position + 4 <= file.Length && frames < MaxFramesWalked)
        {
            if (!TryReadFrame(file.Slice(position, 4), out var length, out var duration))
            {
                if (frames == 0)
                {
                    position++;
                    if (position > 65_536)
                    {
                        return null;
                    }

                    continue;
                }

                break;
            }

            // A Xing or Info frame only describes the stream and holds no sound.
            var describesTheStream = frames == 0 && ContainsInfoTag(file.Slice(position, Math.Min(Math.Min(length, file.Length - position), 64)));
            if (!describesTheStream)
            {
                seconds += duration;
                frames++;
            }

            position += length;
        }

        return frames > 0 ? seconds : null;
    }

    private static bool ContainsInfoTag(ReadOnlySpan<byte> frame)
        => frame.IndexOf("Xing"u8) >= 0 || frame.IndexOf("Info"u8) >= 0;

    private static readonly int[] BitratesV1L3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] BitratesV2L3 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
    private static readonly int[] RatesV1 = [44100, 48000, 32000, 0];

    private static bool TryReadFrame(ReadOnlySpan<byte> header, out int length, out double duration)
    {
        length = 0;
        duration = 0;
        if (header[0] != 0xFF || (header[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        var versionBits = (header[1] >> 3) & 0b11;
        var layerBits = (header[1] >> 1) & 0b11;
        if (versionBits == 0b01 || layerBits != 0b01)
        {
            // Reserved version, or not Layer III (the only layer the speech providers return).
            return false;
        }

        var bitrateIndex = header[2] >> 4;
        var rateIndex = (header[2] >> 2) & 0b11;
        if (bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return false;
        }

        var mpeg1 = versionBits == 0b11;
        var baseRate = RatesV1[rateIndex];
        var sampleRate = mpeg1 ? baseRate : versionBits == 0b10 ? baseRate / 2 : baseRate / 4;
        var bitrate = (mpeg1 ? BitratesV1L3 : BitratesV2L3)[bitrateIndex] * 1000;
        var samples = mpeg1 ? 1152 : 576;
        var padding = (header[2] >> 1) & 1;
        length = (mpeg1 ? 144 : 72) * bitrate / sampleRate + padding;
        duration = samples / (double)sampleRate;
        return length > 4;
    }
}
