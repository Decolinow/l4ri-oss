using System.IO.Compression;

namespace Lari.AI.Documents.Security;

/// <summary>
/// Limits applied by <see cref="ZipBombGuard"/> to an archive.
/// </summary>
/// <param name="MaxEntryCount">Maximum number of entries in the archive.</param>
/// <param name="MaxSingleEntryUncompressedBytes">Maximum bytes a single entry may inflate to.</param>
/// <param name="MaxTotalUncompressedBytes">Maximum bytes the whole archive may inflate to.</param>
/// <param name="MaxCompressionRatio">Maximum inflated-to-compressed ratio per entry.</param>
public sealed record ZipBombLimits(
    int MaxEntryCount = 5_000,
    long MaxSingleEntryUncompressedBytes = 200L * 1024 * 1024, // 200 MB
    long MaxTotalUncompressedBytes = 500L * 1024 * 1024, // 500 MB
    double MaxCompressionRatio = 200) // uncompressed / compressed
{
    /// <summary>The limits used when none are given: 5,000 entries, 200 MB for one entry, 500 MB in total and a compression ratio of 200.</summary>
    public static ZipBombLimits Default { get; } = new();
}

/// <summary>
/// OOXML formats (.docx, .xlsx) are ZIP archives. Handing an untrusted
/// stream straight to <c>DocumentFormat.OpenXml</c>/<c>ExcelDataReader</c>
/// has no built-in limit on decompressed size or entry count, so a small,
/// highly-compressed file can exhaust memory (a "zip bomb").
/// <para>
/// The central directory records each entry's uncompressed size, but that
/// value is attacker-controlled and says nothing about what the data really
/// inflates to. The guard therefore uses the declared sizes only as an early
/// rejection hint and then inflates every entry, counting the bytes actually
/// produced against per-entry and archive-wide caps.
/// </para>
/// <para>
/// Callers select the guard by content (the ZIP signature), not by file name,
/// so a renamed archive is still inspected.
/// </para>
/// </summary>
public static class ZipBombGuard
{
    private const int CopyBufferSize = 81_920;

    private static readonly byte[] LocalFileHeaderSignature = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] EmptyArchiveSignature = [0x50, 0x4B, 0x05, 0x06];

    /// <summary>
    /// Returns <c>true</c> when the seekable stream starts with a ZIP local
    /// file header or an empty-archive signature. The stream position is
    /// restored before returning.
    /// </summary>
    public static bool IsZipArchive(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            throw new NotSupportedException(
                "ZipBombGuard requires a seekable stream to inspect and then rewind.");
        }

        var startPosition = stream.Position;
        try
        {
            var header = new byte[4];
            var read = 0;
            while (read < header.Length)
            {
                var n = stream.Read(header, read, header.Length - read);
                if (n == 0) break;
                read += n;
            }

            return read == header.Length
                && (header.AsSpan().SequenceEqual(LocalFileHeaderSignature)
                    || header.AsSpan().SequenceEqual(EmptyArchiveSignature));
        }
        finally
        {
            stream.Position = startPosition;
        }
    }

    /// <summary>
    /// Validates the stream with the default limits when its content is a ZIP
    /// archive. Other content is left untouched.
    /// </summary>
    public static void ValidateIfZipArchive(Stream stream) => ValidateIfZipArchive(stream, CancellationToken.None);

    /// <summary>
    /// Validates the stream with the default limits when its content is a ZIP archive, and stops with
    /// <see cref="OperationCanceledException"/> when the token is cancelled. Other content is left untouched.
    /// </summary>
    public static void ValidateIfZipArchive(Stream stream, CancellationToken cancellationToken)
    {
        if (IsZipArchive(stream))
        {
            Validate(stream, ZipBombLimits.Default, cancellationToken);
        }
    }

    /// <summary>Validates the archive with <see cref="ZipBombLimits.Default"/>; see <see cref="Validate(Stream, ZipBombLimits)"/>.</summary>
    /// <param name="stream">Seekable stream that holds the ZIP archive; its position is restored.</param>
    /// <exception cref="InvalidDataException">The content is not a valid archive or exceeds a default limit.</exception>
    /// <exception cref="NotSupportedException">The stream is not seekable.</exception>
    public static void Validate(Stream stream) => Validate(stream, ZipBombLimits.Default, CancellationToken.None);

    /// <summary>
    /// Inflates every entry of the archive and refuses it when the archive
    /// exceeds <paramref name="limits"/>. The stream is rewound to its
    /// original position afterwards.
    /// </summary>
    public static void Validate(Stream stream, ZipBombLimits limits) => Validate(stream, limits, CancellationToken.None);

    /// <summary>
    /// Inflates every entry of the archive and refuses it when the archive exceeds <paramref name="limits"/>, checking
    /// <paramref name="cancellationToken"/> between reads so a large archive does not keep working after the caller gave up.
    /// The stream is rewound to its original position afterwards.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static void Validate(Stream stream, ZipBombLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(limits);

        if (!stream.CanSeek)
        {
            throw new NotSupportedException(
                "ZipBombGuard requires a seekable stream to inspect and then rewind.");
        }

        var startPosition = stream.Position;
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > limits.MaxEntryCount)
            {
                throw new InvalidDataException(
                    $"The archive contains {archive.Entries.Count} compressed entries, exceeding the limit of {limits.MaxEntryCount}.");
            }

            // Early rejection based on the declared sizes. These values are not
            // trusted: the inflation pass below enforces the real limits.
            var declaredTotal = 0L;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length > limits.MaxSingleEntryUncompressedBytes)
                {
                    throw new InvalidDataException(
                        $"The entry '{entry.FullName}' exceeds the maximum allowed uncompressed size.");
                }

                declaredTotal += entry.Length;
                if (declaredTotal > limits.MaxTotalUncompressedBytes)
                {
                    throw new InvalidDataException(
                        "The total uncompressed size of the archive exceeds the allowed limit.");
                }

                if (entry.CompressedLength > 0
                    && entry.Length / (double)entry.CompressedLength > limits.MaxCompressionRatio)
                {
                    throw new InvalidDataException(
                        $"The entry '{entry.FullName}' has a suspicious compression ratio.");
                }
            }

            // Real inflation pass: count the bytes actually produced, not the
            // declared sizes, and stop as soon as a cap is crossed. Note that
            // System.IO.Compression caps each entry's output at its declared
            // length, so this pass is defence in depth against readers or
            // library versions that do not.
            var buffer = new byte[CopyBufferSize];
            var inflatedTotal = 0L;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var inflatedEntry = 0L;
                using var entryStream = entry.Open();
                int read;
                while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    inflatedEntry += read;
                    inflatedTotal += read;

                    if (inflatedEntry > limits.MaxSingleEntryUncompressedBytes)
                    {
                        throw new InvalidDataException(
                            $"The entry '{entry.FullName}' inflates beyond the maximum allowed uncompressed size.");
                    }

                    if (inflatedTotal > limits.MaxTotalUncompressedBytes)
                    {
                        throw new InvalidDataException(
                            "The total uncompressed size of the archive exceeds the allowed limit.");
                    }
                }

                if (entry.CompressedLength > 0
                    && inflatedEntry / (double)entry.CompressedLength > limits.MaxCompressionRatio)
                {
                    throw new InvalidDataException(
                        $"The entry '{entry.FullName}' has a suspicious compression ratio.");
                }
            }
        }
        finally
        {
            stream.Position = startPosition;
        }
    }
}
