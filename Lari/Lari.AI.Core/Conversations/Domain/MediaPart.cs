using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Core.Conversations.Domain;

/// <summary>What kind of file a <see cref="MediaPart"/> refers to.</summary>
public enum MediaPartKind
{
    /// <summary>A still image.</summary>
    Image,
    /// <summary>A video.</summary>
    Video,
    /// <summary>An audio file.</summary>
    Audio,
    /// <summary>Any other file.</summary>
    File
}

/// <summary>Whether the file behind a <see cref="MediaPart"/> can still be read.</summary>
public enum MediaPartState
{
    /// <summary>The file can be read.</summary>
    Available,
    /// <summary>The retention passed.</summary>
    Expired,
    /// <summary>The file was removed early.</summary>
    Deleted
}

/// <summary>
/// A reference to a file of the user media store that a message carries (never the bytes). It is stored in the message metadata under
/// <see cref="ChatMessageKinds.MediaPartsKey"/> as a JSON array; the property names (camelCase, lower-case <c>kind</c> and <c>state</c>, ISO
/// 8601 <c>expiresAt</c>) are the ones of the <c>MediaPart</c> type of the web client.
/// </summary>
/// <param name="MediaId">Identifier of the file in the user media store.</param>
/// <param name="Kind">The kind of file.</param>
/// <param name="ContentType">The media type of the file.</param>
/// <param name="SizeBytes">Size of the file in bytes.</param>
/// <param name="ExpiresAt">The instant after which the file cannot be read.</param>
/// <param name="State">Whether the file can still be read.</param>
public sealed record MediaPart(
    string MediaId,
    MediaPartKind Kind,
    string ContentType,
    long SizeBytes,
    DateTimeOffset ExpiresAt,
    MediaPartState State = MediaPartState.Available)
{
    /// <summary>The file name to offer on download; optional.</summary>
    public string? FileName { get; init; }
    /// <summary>Width in pixels of an image or video.</summary>
    public int? Width { get; init; }
    /// <summary>Height in pixels of an image or video.</summary>
    public int? Height { get; init; }
    /// <summary>Length of a video or audio file in seconds.</summary>
    public double? DurationSeconds { get; init; }
    /// <summary>The cover frame of a video, itself a stored image.</summary>
    public string? PosterMediaId { get; init; }
    /// <summary>The captions of a video, itself a stored WebVTT file of the user media store.</summary>
    public string? CaptionsMediaId { get; init; }
    /// <summary>The BCP 47 language of the captions (<c>pt-BR</c>); optional.</summary>
    public string? CaptionsLanguage { get; init; }

    /// <summary>JSON options of the stored form: camelCase, enum names in lower camel case, no nulls.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>The JSON array of <paramref name="parts"/> as stored in the message metadata.</summary>
    public static string Serialize(IReadOnlyList<MediaPart> parts) => JsonSerializer.Serialize(parts, JsonOptions);

    /// <summary>
    /// Reads the parts of a stored message. A missing, blank or malformed value gives an empty list, never an error, so one bad row cannot
    /// break a history.
    /// </summary>
    public static IReadOnlyList<MediaPart> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var parts = JsonSerializer.Deserialize<List<MediaPart>>(json, JsonOptions);
            return parts is null
                ? []
                : parts.Where(part => part is not null && !string.IsNullOrWhiteSpace(part.MediaId)).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
