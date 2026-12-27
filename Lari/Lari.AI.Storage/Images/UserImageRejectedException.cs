namespace Lari.AI.Storage.Images;

/// <summary>
/// A user image was refused. <see cref="Code"/> is the stable error code the upload route answers with and
/// <see cref="StatusCode"/> the HTTP status that goes with it.
/// </summary>
public sealed class UserImageRejectedException : Exception
{
    /// <summary>The image is larger than <c>Lari:UserMedia:MaxImageBytes</c>.</summary>
    public const string TooLarge = "image_too_large";

    /// <summary>The first bytes are not a PNG, JPEG or WebP signature.</summary>
    public const string TypeNotSupported = "image_type_not_supported";

    /// <summary>The headers or the chunk structure are not those of a well-formed image of the sniffed type.</summary>
    public const string Malformed = "image_malformed";

    /// <summary>Bytes follow the end of the image (a hidden payload, or a second picture).</summary>
    public const string TrailingData = "image_trailing_data";

    /// <summary>The image is animated.</summary>
    public const string Animated = "image_animated";

    /// <summary>The shorter side is under 256 px or the longer side is over 4096 px.</summary>
    public const string Dimensions = "image_dimensions";

    /// <summary>Builds the exception.</summary>
    /// <param name="code">One of the code constants of this type.</param>
    /// <param name="message">What is wrong, for the person who attached the image.</param>
    public UserImageRejectedException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>The stable error code.</summary>
    public string Code { get; }

    /// <summary>The HTTP status the code maps to: 413 for a size, 415 for an unsupported type, 400 otherwise.</summary>
    public int StatusCode => Code switch
    {
        TooLarge => 413,
        TypeNotSupported => 415,
        _ => 400,
    };
}
