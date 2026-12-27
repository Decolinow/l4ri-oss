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
    private readonly Func<byte[], OcrRecognition> _recognize;
    private TesseractEngine? _engine;
    private readonly SemaphoreSlim _engineLock = new(1, 1);

    /// <summary>
    /// Creates the service. The Tesseract engine (default engine mode) starts at the first recognition, so a host whose language data or native
    /// libraries are missing still parses documents: that recognition fails instead. The service disposes the engine.
    /// </summary>
    /// <param name="options">The engine settings.</param>
    public TesseractOcrService(IOptions<TesseractOptions> options)
    {
        var opts = options.Value;
        _recognize = imageBytes =>
        {
            _engine ??= new TesseractEngine(opts.DataPath, opts.Language, EngineMode.Default);
            using var pix = Pix.LoadFromMemory(imageBytes);
            var turnable = Math.Min(pix.Width, pix.Height) >= MinTurnableSide;
            return BestOrientation(
                quarterTurns => Read(_engine, pix, quarterTurns, opts.ValueConfidence),
                turnable ? opts.RotationRetryBelowConfidence : 0f);
        };
    }

    // Smaller images (icons, rules, small logos) are not worth three more recognitions.
    private const int MinTurnableSide = 200;

    // How much surer a turned reading must be to replace the upright one, so that noise does not turn a page.
    private const float RotationGain = 0.1f;

    // With nothing read upright there is no reading to beat: a turned one must be fairly sure and hold a word, or a picture
    // without words would get whatever noise a turn produces.
    private const float BlankRotationConfidence = 0.6f;
    private const int BlankRotationWordLength = 3;

    private static OcrRecognition Read(TesseractEngine engine, Pix pix, int quarterTurns, float valueConfidence)
    {
        if (quarterTurns == 0)
        {
            return ReadPix(engine, pix, valueConfidence);
        }

        using var turned = pix.Rotate90(quarterTurns == 3 ? -1 : 1);
        if (quarterTurns != 2)
        {
            return ReadPix(engine, turned, valueConfidence);
        }

        using var upsideDown = turned.Rotate90(1);
        return ReadPix(engine, upsideDown, valueConfidence);
    }

    private static OcrRecognition ReadPix(TesseractEngine engine, Pix pix, float valueConfidence)
    {
        using var page = engine.Process(pix);
        var recognition = new OcrRecognition(page.GetText() ?? "", page.GetMeanConfidence());
        using var words = page.GetIterator();
        words.Begin();
        var read = new List<(string Word, float Confidence)>();
        do
        {
            if (words.GetText(PageIteratorLevel.Word) is { } word)
            {
                read.Add((word, words.GetConfidence(PageIteratorLevel.Word) / 100f));
            }
        }
        while (words.Next(PageIteratorLevel.Word));

        using var lines = page.GetIterator();
        lines.Begin();
        var readLines = new List<OcrLine>();
        do
        {
            if (lines.GetText(PageIteratorLevel.TextLine)?.Trim() is { Length: > 0 } line)
            {
                readLines.Add(new OcrLine(line, lines.GetConfidence(PageIteratorLevel.TextLine) / 100f));
            }
        }
        while (lines.Next(PageIteratorLevel.TextLine));

        return recognition with { DoubtfulValues = DoubtfulValues(read, valueConfidence), Lines = readLines };
    }

    /// <summary>The words that hold a digit and were read below <paramref name="below"/>.</summary>
    internal static IReadOnlyList<string> DoubtfulValues(IEnumerable<(string Word, float Confidence)> words, float below)
        => [.. words.Where(w => w.Confidence < below && w.Word.Any(char.IsDigit)).Select(w => w.Word.Trim()).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The upright reading, or, when it is poor (blank, or below <paramref name="retryBelow"/>), the surest of the readings at 90, 270
    /// and 180 degrees that beats it. <paramref name="readAt"/> takes the clockwise quarter turns; a <paramref name="retryBelow"/> of
    /// zero or less never turns the image.
    /// </summary>
    internal static OcrRecognition BestOrientation(Func<int, OcrRecognition> readAt, float retryBelow)
    {
        var upright = readAt(0);
        if (retryBelow <= 0f || !IsPoor(upright, retryBelow))
        {
            return upright;
        }

        var best = upright;
        var blank = string.IsNullOrWhiteSpace(upright.Text);
        var toBeat = blank ? BlankRotationConfidence : (upright.Confidence ?? 0f) + RotationGain;
        foreach (var quarterTurns in (int[])[1, 3, 2])
        {
            var turned = readAt(quarterTurns);
            if (string.IsNullOrWhiteSpace(turned.Text) || !(turned.Confidence >= toBeat) || (blank && !HasWord(turned.Text)))
            {
                continue;
            }

            (best, toBeat) = (turned with { QuarterTurns = quarterTurns }, turned.Confidence.Value);
            if (!IsPoor(turned, retryBelow))
            {
                break;
            }
        }

        return best;
    }

    private static bool HasWord(string text)
    {
        var run = 0;
        foreach (var character in text)
        {
            run = char.IsLetterOrDigit(character) ? run + 1 : 0;
            if (run >= BlankRotationWordLength)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPoor(OcrRecognition reading, float below)
        => string.IsNullOrWhiteSpace(reading.Text) || reading.Confidence < below;

    /// <summary>Uses a substitute recognizer (tests exercise the engine lock through this seam).</summary>
    internal TesseractOcrService(Func<byte[], string> recognize)
    {
        _recognize = imageBytes => new OcrRecognition(recognize(imageBytes));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Recognitions run one at a time: the call first waits for the engine lock (cancellation applies only to that wait), then decodes the image and recognizes it on the calling thread. The text is trimmed; an image
    /// that holds no text gives an empty string. <paramref name="contentType"/> is not used (the image format is detected from the bytes).
    /// </remarks>
    public async Task<string> ExtractTextAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default)
        => (await RecognizeAsync(imageBytes, contentType, cancellationToken).ConfigureAwait(false)).Text;

    /// <inheritdoc/>
    public async Task<OcrRecognition> RecognizeAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default)
    {
        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var recognition = _recognize(imageBytes);
            return recognition with { Text = recognition.Text.Trim() };
        }
        finally
        {
            _engineLock.Release();
        }
    }

    /// <summary>Disposes the Tesseract engine and the engine lock.</summary>
    public void Dispose()
    {
        _engine?.Dispose();
        _engineLock.Dispose();
    }
}
