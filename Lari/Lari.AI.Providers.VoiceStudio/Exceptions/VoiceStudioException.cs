using System.Net;

namespace Lari.AI.Providers.VoiceStudio.Exceptions;

/// <summary>A safe, provider-specific error returned by the local VoiceStudio service.</summary>
public sealed class VoiceStudioException(
    string message,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>The HTTP status code of the VoiceStudio answer, or <see langword="null"/> when there was none (for example a timeout).</summary>
    public HttpStatusCode? StatusCode { get; } = statusCode;
}
