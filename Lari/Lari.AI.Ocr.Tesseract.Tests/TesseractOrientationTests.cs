using Lari.AI.Core.Documents.Ports;
using Lari.AI.Ocr.Tesseract;
using Xunit;

namespace Lari.AI.Ocr.Tesseract.Tests;

/// <summary>A poor upright reading is retried turned; the engine is replaced by a reading per quarter turn.</summary>
public sealed class TesseractOrientationTests
{
    [Fact]
    public void AGoodUprightReadingIsNeverTurned()
    {
        var turns = new List<int>();

        var result = TesseractOcrService.BestOrientation(turn => { turns.Add(turn); return new OcrRecognition("words", 0.9f); }, 0.65f);

        Assert.Equal("words", result.Text);
        Assert.Equal([0], turns);
    }

    [Fact]
    public void ASidewaysPageIsReadTurnedAndTheSearchStopsAtAGoodReading()
    {
        var turns = new List<int>();

        var result = TesseractOcrService.BestOrientation(
            turn => { turns.Add(turn); return turn == 3 ? new OcrRecognition("words", 0.9f) : new OcrRecognition("~|;", 0.2f); }, 0.65f);

        Assert.Equal("words", result.Text);
        Assert.Equal(3, result.QuarterTurns);
        Assert.Equal([0, 1, 3], turns);
    }

    [Fact]
    public void ATurnedReadingThatIsNotClearlySurerDoesNotReplaceTheUprightOne()
    {
        var result = TesseractOcrService.BestOrientation(
            turn => turn == 0 ? new OcrRecognition("faint words", 0.4f) : new OcrRecognition("noise", 0.45f), 0.65f);

        Assert.Equal("faint words", result.Text);
    }

    [Fact]
    public void BlankReadingsStayBlankAndZeroTurnsTheRetryOff()
    {
        var calls = 0;
        OcrRecognition Blank(int turn) { calls++; return new OcrRecognition("", 0.95f); }

        Assert.Equal("", TesseractOcrService.BestOrientation(Blank, 0.65f).Text);
        Assert.Equal(4, calls);
        TesseractOcrService.BestOrientation(Blank, 0f);
        Assert.Equal(5, calls);
    }

    [Fact]
    public void OnlyUnsureWordsWithDigitsAreDoubtfulValues()
    {
        var doubtful = TesseractOcrService.DoubtfulValues([("folnetos", 0.4f), ("44h", 0.6f), ("2026", 0.97f), ("44h", 0.7f)], 0.85f);

        Assert.Equal(["44h"], doubtful);
    }

    [Theory]
    [InlineData("noise", 0.3f)]
    [InlineData("~ | ; a1", 0.9f)]
    public void TurnedNoiseDoesNotReplaceABlankReading(string text, float confidence)
    {
        var result = TesseractOcrService.BestOrientation(
            turn => turn == 0 ? new OcrRecognition("", 0.95f) : new OcrRecognition(text, confidence), 0.65f);

        Assert.Equal("", result.Text);
    }
}
