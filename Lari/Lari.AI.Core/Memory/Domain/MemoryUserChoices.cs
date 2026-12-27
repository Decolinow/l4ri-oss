using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// What a person decided about their own long-term memory: paused altogether, or off for some conversations. Kept among
/// their preferences. Paused means nothing new is remembered and nothing remembered is used; an excluded conversation
/// adds nothing to the memory.
/// </summary>
public sealed record MemoryUserChoices(bool Paused, IReadOnlySet<string> ExcludedSessions)
{
    /// <summary>The preference key of the pause.</summary>
    public const string PausedKey = "memoryPaused";

    /// <summary>The prefix of the key of an excluded conversation, followed by its session id.</summary>
    public const string ExcludedPrefix = "memorySkip:";

    /// <summary>The most conversations one person can exclude.</summary>
    public const int MaxExcludedSessions = 500;

    private static readonly MemoryUserChoices None = new(false, new HashSet<string>());

    /// <summary>Whether a session id can be kept in a preference key: 1 to 64 letters, digits, hyphens or underscores.</summary>
    public static bool IsSessionId(string? sessionId)
        => sessionId is { Length: > 0 and <= 64 }
            && sessionId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    /// <summary>Whether a fact told in this conversation may be remembered.</summary>
    public bool Remembers(string? sessionId)
        => !Paused && (sessionId is null || !ExcludedSessions.Contains(sessionId.Trim()));

    /// <summary>Reads the choices from a preferences document; a person who never chose remembers everything.</summary>
    public static MemoryUserChoices From(IReadOnlyDictionary<string, string>? values)
        => values is null
            ? None
            : new(
                values.GetValueOrDefault(PausedKey) == "on",
                values.Keys.Where(key => key.StartsWith(ExcludedPrefix, StringComparison.Ordinal))
                    .Select(key => key[ExcludedPrefix.Length..])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>The choices of a user; everything is remembered on a host that stores no preferences.</summary>
    public static async ValueTask<MemoryUserChoices> ReadAsync(
        IUserPreferencesStore? preferences, string tenantId, string userId, CancellationToken cancellationToken = default)
        => preferences is null ? None : From((await preferences.GetAsync(tenantId, userId, cancellationToken))?.Values);
}
