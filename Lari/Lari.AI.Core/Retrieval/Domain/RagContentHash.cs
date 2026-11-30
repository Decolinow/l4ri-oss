using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Content hash of a RAG document: SHA-256 (lower-case hex) of the UTF-8 text with line endings normalized to <c>\n</c>, so the
/// same file saved with Windows or Unix line endings is the same content. A collection uses it to recognize a document that was
/// already uploaded.
/// </summary>
public static class RagContentHash
{
    /// <summary>
    /// Computes the content hash used to detect duplicate documents; a null content is treated as empty text.
    /// </summary>
    public static string Compute(string? content)
    {
        var normalized = (content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }
}
