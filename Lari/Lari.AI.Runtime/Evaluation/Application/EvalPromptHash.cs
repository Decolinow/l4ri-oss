using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>A stable hash of the prompts a run used, so two reports can say whether the prompts changed between them.</summary>
public static class EvalPromptHash
{
    /// <summary>
    /// The lower-case SHA-256 (64 hex characters) of the prompts. The order of the pairs, the case of the keys and the line endings do not
    /// matter; any other change to a key or a text changes the hash. An empty set has a hash of its own.
    /// </summary>
    public static string Compute(IEnumerable<KeyValuePair<string, string>> prompts)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        var text = new StringBuilder();
        foreach (var prompt in prompts.OrderBy(p => p.Key.ToLowerInvariant(), StringComparer.Ordinal))
        {
            text.Append(prompt.Key.ToLowerInvariant().Length).Append(':').Append(prompt.Key.ToLowerInvariant());
            var content = (prompt.Value ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            text.Append(content.Length).Append(':').Append(content).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
