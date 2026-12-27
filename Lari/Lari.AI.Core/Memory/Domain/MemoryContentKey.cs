using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>When two memories hold the same content: equal once trimmed, with whitespace runs collapsed and case ignored.</summary>
public static class MemoryContentKey
{
    /// <summary>The form two contents are compared in.</summary>
    public static string Normalize(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    /// <summary>A fixed-length key of the normalized content, for a unique index per tenant and user.</summary>
    public static string Compute(string content)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(content))));

    /// <summary>
    /// The key of a content within a scope, so that two agents may each keep the same fact privately. A shared memory
    /// (<paramref name="agentScope"/> null) has the same key as <see cref="Compute(string)"/>.
    /// </summary>
    public static string Compute(string content, string? agentScope)
        => agentScope is null ? Compute(content) : $"{Compute(content)}:{agentScope}";
}
