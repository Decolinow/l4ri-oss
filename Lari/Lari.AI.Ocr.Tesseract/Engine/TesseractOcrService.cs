using Lari.AI.Core.Documents.Ports;
using Microsoft.Extensions.Options;
using Tesseract;

namespace Lari.AI.Ocr.Tesseract;

/// <summary>
/// Tesseract-backed <see cref="IOcrService"/>. A <see cref="TesseractEngine"/>
/// is not safe for concurrent use, so every recognition is serialised behind
/// a single lock.
/// </summary>
public sealed class TesseractOcrService : IOcrService, IDisposable
{
    private readonly Func<byte[], string> _recognize;
    private readonly IDisposable? _owned;
    private readonly SemaphoreSlim _engineLock = new(1, 1);

    /// <summary>Creates the service and starts the Tesseract engine (default engine mode) with the configured data folder and language; the service disposes the engine.</summary>
    /// <param name="options">The engine settings; they are read once, here.</param>
    public TesseractOcrService(IOptions<TesseractOptions> options)
    {
        var opts = options.Value;
        var engine = new TesseractEngine(opts.DataPath, opts.Language, EngineMode.Default);
        _owned = engine;
        _recognize = imageBytes =>
        {
            using var pix = Pix.LoadFromMemory(imageBytes);
            using var page = engine.Process(pix);
            return page.GetText() ?? "";
        };
    }

    /// <summary>Uses a substitute recognizer (tests exercise the engine lock through this seam).</summary>
    internal TesseractOcrService(Func<byte[], string> recognize)
    {
        _recognize = recognize;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Recognitions run one at a time: the call first waits for the engine lock (cancellation applies only to that wait), then decodes the image and recognizes it on the calling thread. The text is trimmed; an image
    /// that holds no text gives an empty string. <paramref name="contentType"/> is not used (the image format is detected from the bytes).
    /// </remarks>
    public async Task<string> ExtractTextAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default)
    {
        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _recognize(imageBytes).Trim();
        }
        finally
        {
            _engineLock.Release();
        }
    }

    /// <summary>Disposes the Tesseract engine and the engine lock.</summary>
    public void Dispose()
    {
        _owned?.Dispose();
        _engineLock.Dispose();
    }
}
