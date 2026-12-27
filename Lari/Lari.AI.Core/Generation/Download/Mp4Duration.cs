using System.Buffers.Binary;

namespace Lari.AI.Core.Generation.Download;

/// <summary>Reads the play length of an MP4 file from its movie header, without decoding anything.</summary>
public static class Mp4Duration
{
    /// <summary>Returns the length in whole seconds (at least 1), or null when the file has no readable movie header.</summary>
    public static int? TryReadSeconds(ReadOnlySpan<byte> file)
    {
        var moov = FindBox(file, "moov");
        if (moov.IsEmpty)
        {
            return null;
        }

        var mvhd = FindBox(moov, "mvhd");
        if (mvhd.Length < 20)
        {
            return null;
        }

        ulong timescale;
        ulong duration;
        if (mvhd[0] == 1)
        {
            if (mvhd.Length < 32)
            {
                return null;
            }

            timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd[20..]);
            duration = BinaryPrimitives.ReadUInt64BigEndian(mvhd[24..]);
        }
        else
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd[12..]);
            duration = BinaryPrimitives.ReadUInt32BigEndian(mvhd[16..]);
        }

        if (timescale == 0 || duration == 0)
        {
            return null;
        }

        var seconds = Math.Round((double)duration / timescale, MidpointRounding.AwayFromZero);
        return seconds is >= 1 and <= 86_400 ? (int)seconds : seconds < 1 ? 1 : null;
    }

    private static ReadOnlySpan<byte> FindBox(ReadOnlySpan<byte> data, string type)
    {
        var offset = 0;
        while (offset + 8 <= data.Length)
        {
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            var header = 8;
            if (size == 1 && offset + 16 <= data.Length)
            {
                size = BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
                header = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(data.Length - offset);
            }

            if (size < (ulong)header || size > (ulong)(data.Length - offset))
            {
                return default;
            }

            if (System.Text.Encoding.ASCII.GetString(data.Slice(offset + 4, 4)) == type)
            {
                return data.Slice(offset + header, (int)size - header);
            }

            offset += (int)size;
        }

        return default;
    }
}
