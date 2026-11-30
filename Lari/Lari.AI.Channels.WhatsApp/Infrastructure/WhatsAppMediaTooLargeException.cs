namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Thrown when inbound media exceeds the configured maximum size. It is raised
/// either from the declared Content-Length or while streaming, so the download
/// is refused before the full payload is held in memory.
/// </summary>
public sealed class WhatsAppMediaTooLargeException : Exception
{
    /// <summary>Creates the exception for the given limit.</summary>
    /// <param name="maxBytes">The configured maximum size in bytes.</param>
    public WhatsAppMediaTooLargeException(long maxBytes)
        : base($"WhatsApp media exceeds the configured maximum of {maxBytes} bytes.")
    {
        MaxBytes = maxBytes;
    }

    /// <summary>The configured maximum size in bytes that was exceeded.</summary>
    public long MaxBytes { get; }
}
