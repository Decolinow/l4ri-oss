namespace Lari.AI.Core.Documents.Ports;

/// <summary>What an OCR engine read in one image.</summary>
/// <param name="Text">The recognised text; empty when none.</param>
/// <param name="Confidence">How sure the engine is, from 0 to 1; <c>null</c> when the engine does not tell.</param>
public sealed record OcrRecognition(string Text, float? Confidence = null)
{
    /// <summary>Words holding a digit (amounts, dates, times) that the engine is not sure of. The mean confidence can be high while one of these is wrong.</summary>
    public IReadOnlyList<string> DoubtfulValues { get; init; } = [];

    /// <summary>The lines read, each with its own confidence; empty when the engine does not tell.</summary>
    public IReadOnlyList<OcrLine> Lines { get; init; } = [];

    /// <summary>Clockwise quarter turns (1 to 3) the image needed to be read; 0 when it was read as it came.</summary>
    public int QuarterTurns { get; init; }
}

/// <summary>One line an OCR engine read.</summary>
/// <param name="Text">The line.</param>
/// <param name="Confidence">How sure the engine is of the line, from 0 to 1.</param>
public sealed record OcrLine(string Text, float Confidence);

/// <summary>Extracts text from images.</summary>
public interface IOcrService
{
    /// <summary>
    /// Returns the text recognised in the image; <paramref name="contentType"/> may be <c>null</c> when unknown.
    /// </summary>
    Task<string> ExtractTextAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The recognised text with the engine's confidence, which lets a caller tell a poor reading. The default has no confidence.
    /// </summary>
    async Task<OcrRecognition> RecognizeAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default)
        => new(await ExtractTextAsync(imageBytes, contentType, cancellationToken).ConfigureAwait(false));
}

/// <summary>Reads the text of an image the local OCR engine read poorly, for example with the vision model of the tenant.</summary>
public interface IOcrFallbackService
{
    /// <summary>
    /// The text of the image, or <c>null</c> when it cannot be read (no usable model, a budget used up, a failed call). Every call is paid by
    /// the tenant and subject to its spend limits.
    /// </summary>
    Task<string?> ReadAsync(string tenantId, byte[] imageBytes, string contentType, CancellationToken cancellationToken = default);
}
