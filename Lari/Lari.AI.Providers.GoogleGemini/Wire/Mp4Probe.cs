using System.Buffers.Binary;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>What the movie header of an MP4 file says.</summary>
/// <param name="HasAudioTrack">True or false when the header lists tracks, null when the header could not be read.</param>
/// <param name="DurationSeconds">The movie duration, or null when it is not stated.</param>
internal sealed record Mp4Info(bool? HasAudioTrack, double? DurationSeconds);

/// <summary>
/// Reads the structure of an MP4 file (boxes only, no decoding) to tell whether it has an audio track and how long it is.
/// The walk is bounded in depth and in the number of boxes, and a box that does not fit in the file ends it. The result is
/// a statement about the file the service returned, so the caller can remove native model audio when it must not be used.
/// </summary>
internal static class Mp4Probe
{
    private const int MaxBoxes = 4096;

    public static Mp4Info Read(ReadOnlySpan<byte> file)
    {
        var budget = MaxBoxes;
        var moov = FindChild(file, "moov", ref budget);
        if (moov is null)
        {
            return new Mp4Info(null, null);
        }

        var movie = file.Slice(moov.Value.Start, moov.Value.Length);
        var hasAudio = false;
        var sawTrack = false;
        double? duration = null;
        foreach (var child in Children(movie, ref budget))
        {
            var body = movie.Slice(child.Start, child.Length);
            switch (child.Type)
            {
                case "mvhd":
                    duration = ReadDuration(body);
                    break;
                case "trak":
                    sawTrack = true;
                    if (IsAudioTrack(body, ref budget))
                    {
                        hasAudio = true;
                    }

                    break;
            }
        }

        return new Mp4Info(sawTrack ? hasAudio : null, duration);
    }

    private static bool IsAudioTrack(ReadOnlySpan<byte> trak, ref int budget)
    {
        if (FindChild(trak, "mdia", ref budget) is not { } mdia)
        {
            return false;
        }

        var media = trak.Slice(mdia.Start, mdia.Length);
        if (FindChild(media, "hdlr", ref budget) is not { } hdlr)
        {
            return false;
        }

        // hdlr: version and flags (4), pre_defined (4), handler_type (4).
        var body = media.Slice(hdlr.Start, hdlr.Length);
        return body.Length >= 12 && body.Slice(8, 4).SequenceEqual("soun"u8);
    }

    private static double? ReadDuration(ReadOnlySpan<byte> mvhd)
    {
        if (mvhd.Length < 20)
        {
            return null;
        }

        uint timescale;
        ulong duration;
        if (mvhd[0] == 1)
        {
            if (mvhd.Length < 32)
            {
                return null;
            }

            timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(mvhd.Slice(24, 8));
        }
        else
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(16, 4));
        }

        return timescale == 0 || duration == 0 ? null : (double)duration / timescale;
    }

    private readonly record struct Box(string Type, int Start, int Length);

    private static Box? FindChild(ReadOnlySpan<byte> container, string type, ref int budget)
    {
        foreach (var box in Children(container, ref budget))
        {
            if (box.Type == type)
            {
                return box;
            }
        }

        return null;
    }

    // Boxes are listed eagerly into a small list so the span-based walk needs no iterator over a span.
    private static List<Box> Children(ReadOnlySpan<byte> container, ref int budget)
    {
        var boxes = new List<Box>();
        var offset = 0;
        while (offset + 8 <= container.Length && budget-- > 0 && boxes.Count < MaxBoxes)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(container.Slice(offset, 4));
            var type = System.Text.Encoding.ASCII.GetString(container.Slice(offset + 4, 4));
            var header = 8;
            if (size == 1)
            {
                if (offset + 16 > container.Length)
                {
                    break;
                }

                size = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(container.Slice(offset + 8, 8)), int.MaxValue);
                header = 16;
            }
            else if (size == 0)
            {
                size = container.Length - offset;
            }

            if (size < header || offset + size > container.Length)
            {
                break;
            }

            boxes.Add(new Box(type, offset + header, (int)(size - header)));
            offset += (int)size;
        }

        return boxes;
    }
}
