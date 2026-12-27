using System.Buffers.Binary;
using Lari.AI.Core.Generation.Download;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class AudioDurationTests
{
    private static byte[] Wav(int sampleRate, int dataBytes, bool streamedSize = false)
    {
        var file = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)(36 + dataBytes));
        "WAVEfmt "u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(24), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(28), (uint)(sampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(34), 16);
        "data"u8.CopyTo(file.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(40), streamedSize ? uint.MaxValue : (uint)dataBytes);
        return file;
    }

    // MPEG-1 Layer III, 128 kbit/s, 44.1 kHz: 417-byte frames of 1152 samples.
    private static byte[] Mp3(int frames, int id3Bytes = 0)
    {
        var file = new byte[id3Bytes == 0 ? 0 : 10 + id3Bytes].Concat(Enumerable.Range(0, frames).SelectMany(_ =>
        {
            var frame = new byte[417];
            frame[0] = 0xFF;
            frame[1] = 0xFB;
            frame[2] = 0x90;
            return frame;
        })).ToArray();
        if (id3Bytes > 0)
        {
            "ID3"u8.CopyTo(file);
            file[3] = 4;
            file[8] = (byte)(id3Bytes >> 7 & 0x7F);
            file[9] = (byte)(id3Bytes & 0x7F);
        }

        return file;
    }

    [Fact]
    public void AWavFileHasItsLengthFromTheByteRate_RoundedUpToWholeSeconds()
    {
        Assert.Equal(3, AudioDuration.TryReadSeconds(Wav(8000, 40000)));
        Assert.Equal(2.5, AudioDuration.TryReadExactSeconds(Wav(8000, 40000)));
        Assert.Equal(1, AudioDuration.TryReadSeconds(Wav(8000, 100)));
    }

    [Fact]
    public void AStreamedWavWithAnUnsetDataSizeUsesTheBytesThatAreThere()
        => Assert.Equal(2, AudioDuration.TryReadSeconds(Wav(8000, 32000, streamedSize: true)));

    [Fact]
    public void AnMp3IsMeasuredByItsFrames_WithOrWithoutATag()
    {
        Assert.Equal(3, AudioDuration.TryReadSeconds(Mp3(100)));
        Assert.Equal(3, AudioDuration.TryReadSeconds(Mp3(100, id3Bytes: 300)));
        Assert.InRange(AudioDuration.TryReadExactSeconds(Mp3(100))!.Value, 2.61, 2.62);
    }

    [Fact]
    public void RawPcmNeedsItsSampleRateFromTheContentTypeOrTheCaller()
    {
        var pcm = new byte[96000];

        Assert.Equal(2, AudioDuration.TryReadSeconds(pcm, "audio/L16;rate=24000"));
        Assert.Equal(2, AudioDuration.TryReadSeconds(pcm, "audio/L16", pcmSampleRate: 24000));
        Assert.Null(AudioDuration.TryReadSeconds(pcm, "audio/L16"));
    }

    [Fact]
    public void BytesThatAreNotAudioOfAKnownFormatHaveNoLength()
    {
        Assert.Null(AudioDuration.TryReadSeconds([]));
        Assert.Null(AudioDuration.TryReadSeconds("<html>not audio at all</html>"u8));
        Assert.Null(AudioDuration.TryReadSeconds("RIFF....WAVE"u8));
        Assert.Null(AudioDuration.TryReadSeconds("OggS\0\0\0\0\0\0\0\0\0\0\0\0"u8));
    }
}
