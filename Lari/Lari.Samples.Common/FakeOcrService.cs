using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Documents.Ports;
using Microsoft.Extensions.AI;

namespace Lari.Samples.Common;

/// <summary>
/// An <see cref="IOcrService"/> that returns the text registered for the SHA-256 of the image bytes, so a sample
/// can ship a tiny synthetic image and get a known text back with no OCR runtime installed. Unknown images return
/// an empty string, like an image with no readable text.
/// </summary>
public sealed class FakeOcrService : IOcrService
{
    private readonly Dictionary<string, string> _texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _requests = [];

    /// <summary>Registers the text that <paramref name="imageBytes"/> will "contain".</summary>
    public FakeOcrService Register(byte[] imageBytes, string text)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        ArgumentNullException.ThrowIfNull(text);
        lock (_texts)
        {
            _texts[Hash(imageBytes)] = text;
        }

        return this;
    }

    /// <summary>Registers the text for an image known only by its SHA-256 (lowercase hex), as an example stores it in a fixture file.</summary>
    public FakeOcrService RegisterHash(string sha256Hex, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        ArgumentNullException.ThrowIfNull(text);
        lock (_texts)
        {
            _texts[sha256Hex.Trim()] = text;
        }

        return this;
    }

    /// <summary>The SHA-256 (lowercase hex) of every image submitted so far, in order.</summary>
    public IReadOnlyList<string> RequestedHashes
    {
        get
        {
            lock (_texts)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>Lowercase hexadecimal SHA-256 of the bytes; the key under which a text is registered.</summary>
    public static string Hash(byte[] imageBytes)
        => Convert.ToHexStringLower(SHA256.HashData(imageBytes));

    /// <inheritdoc />
    public Task<string> ExtractTextAsync(byte[] imageBytes, string? contentType = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hash = Hash(imageBytes);
        lock (_texts)
        {
            _requests.Add(hash);
            return Task.FromResult(_texts.GetValueOrDefault(hash, string.Empty));
        }
    }
}

/// <summary>Helpers that pin embedding vectors, so a retrieval example can state which text should be nearest.</summary>
public static class FakeVectorEmbeddingSeed
{
    /// <summary>The vector <see cref="DeterministicEmbeddingGenerator"/> returns for <paramref name="text"/>.</summary>
    public static async Task<float[]> VectorOfAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var generator = new DeterministicEmbeddingGenerator();
        var embeddings = await generator.GenerateAsync([text]).ConfigureAwait(false);
        return embeddings[0].Vector.ToArray();
    }

    /// <summary>Cosine similarity of two vectors of equal length, in [-1, 1]; 0 when either has no magnitude.</summary>
    public static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Count != right.Count)
        {
            throw new ArgumentException("Vectors must have the same length.");
        }

        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var i = 0; i < left.Count; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        return leftNorm == 0 || rightNorm == 0 ? 0 : dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }
}
