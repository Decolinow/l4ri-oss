using Lari.AI.Ocr.Tesseract;
using Xunit;

namespace Lari.AI.Ocr.Tesseract.Tests;

/// <summary>
/// A TesseractEngine must not be driven from two threads at once. These tests
/// use the internal recognizer seam so they run without native tessdata.
/// </summary>
public sealed class TesseractOcrServiceConcurrencyTests
{
    [Fact]
    public async Task ConcurrentCalls_AreSerialisedThroughTheEngine()
    {
        var gate = new ManualResetEventSlim(initialState: false);
        var entered = 0;
        var maxConcurrent = 0;
        var active = 0;

        using var service = new TesseractOcrService(bytes =>
        {
            var now = Interlocked.Increment(ref active);
            Interlocked.Increment(ref entered);
            InterlockedMax(ref maxConcurrent, now);
            gate.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref active);
            return "text";
        });

        var token = TestContext.Current.CancellationToken;
        var first = Task.Run(() => service.ExtractTextAsync([1, 2, 3], "image/png", token), token);

        // Wait until the first call is inside the engine and blocked on the gate.
        for (var i = 0; Volatile.Read(ref entered) < 1 && i < 500; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), token);
        }

        // The second call must be waiting for the lock, not inside the engine.
        var second = service.ExtractTextAsync([4, 5, 6], "image/png", token);
        await Task.Delay(TimeSpan.FromMilliseconds(200), token);
        Assert.Equal(1, Volatile.Read(ref entered));

        gate.Set();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(["text", "text"], results);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task ExtractTextAsync_TrimsTheRecognizedText()
    {
        using var service = new TesseractOcrService(_ => "  invoice 42 \n");

        var text = await service.ExtractTextAsync([1], null, TestContext.Current.CancellationToken);

        Assert.Equal("invoice 42", text);
    }

    private static void InterlockedMax(ref int target, int candidate)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (candidate <= seen)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, seen) != seen);
    }
}
