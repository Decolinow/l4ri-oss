namespace Lari.AI.Core.Generation.Domain;

/// <summary>Reads the model of an image request (<see cref="ImageGenerationRequest.ModelId"/>).</summary>
public static class ImageModelIds
{
    private const int MaxLength = 200;

    /// <summary>
    /// The model a request runs with: the one it names, or <paramref name="configured"/> when it names none. A name that is not a
    /// usable model id (over 200 characters, anything but letters, digits and <c>-_.:/</c>, or a <c>..</c> segment) throws
    /// <see cref="ArgumentException"/>, so it never reaches a URL or a form field.
    /// </summary>
    /// <param name="requested">The model of the request; <c>null</c> or blank for none.</param>
    /// <param name="configured">The model the client is configured with.</param>
    public static string Resolve(string? requested, string configured)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return configured;
        }

        return requested.Length <= MaxLength && !requested.Contains("..", StringComparison.Ordinal)
            && requested.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/')
                ? requested
                : throw new ArgumentException("The requested image model is not a valid model id.", nameof(requested));
    }
}
