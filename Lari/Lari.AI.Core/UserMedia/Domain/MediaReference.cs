namespace Lari.AI.Core.UserMedia.Domain;

/// <summary>
/// What an agent is told about a media item the user attached to a message: enough to talk about it and to ask a host tool to open
/// it, never the bytes. The reference is a snapshot taken when the run was accepted; <see cref="Ports.IRunMediaReferences"/> hands it to
/// tools, and the bytes stay behind the owner-and-expiry checks of the user media store.
/// </summary>
/// <param name="MediaId">The id in the per-user media store.</param>
/// <param name="Kind"><c>image</c>, <c>video</c>, <c>audio</c> or <c>file</c>, taken from the content type.</param>
/// <param name="ContentType">The media type of the stored bytes.</param>
/// <param name="SizeBytes">The size of the stored bytes.</param>
/// <param name="Width">Pixel width of an image; <c>null</c> for other media.</param>
/// <param name="Height">Pixel height of an image; <c>null</c> for other media.</param>
/// <param name="ExpiresAt">When the bytes stop being readable.</param>
public sealed record MediaReference(
    string MediaId,
    string Kind,
    string ContentType,
    long SizeBytes,
    int? Width,
    int? Height,
    DateTimeOffset ExpiresAt)
{
    /// <summary>The kind of an image.</summary>
    public const string ImageKind = "image";

    /// <summary>The kind of a video.</summary>
    public const string VideoKind = "video";

    /// <summary>The kind of an audio file.</summary>
    public const string AudioKind = "audio";

    /// <summary>The kind of any other file.</summary>
    public const string FileKind = "file";

    /// <summary>The kind that goes with <paramref name="contentType"/> (<c>image/png</c> is <c>image</c>, an unknown type is <c>file</c>).</summary>
    /// <param name="contentType">A media type.</param>
    public static string KindOf(string? contentType)
    {
        var type = contentType?.Trim() ?? string.Empty;
        if (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return ImageKind;
        if (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return VideoKind;
        if (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return AudioKind;
        return FileKind;
    }

    /// <summary>Builds the reference of a stored record.</summary>
    /// <param name="record">The record, already checked as the caller's and available.</param>
    public static MediaReference From(UserMediaRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var kind = KindOf(record.ContentType);
        return new MediaReference(
            record.MediaId, kind, record.ContentType, record.SizeBytes,
            kind == ImageKind ? record.Width : null, kind == ImageKind ? record.Height : null, record.ExpiresAt);
    }
}
