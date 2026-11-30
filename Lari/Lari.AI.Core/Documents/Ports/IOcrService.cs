namespace Lari.AI.Core.Documents.Ports;

/// <summary>Extracts text from images.</summary>
public interface IOcrService
{
    /// <summary>
    /// Returns the text recognised in the image; <paramref name="contentType"/> may be <c>null</c> when unknown.
    /// </summary>
    Task<string> ExtractTextAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default);
}
