namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Looks at the text of a memory before any backend, embedding call or audit entry sees it. A guard that returns a reason refuses
/// the write; the reason names the kind of problem and never repeats the text.
/// </summary>
public interface IMemoryWriteGuard
{
    /// <summary>The reason the text must not be stored as a memory, or <see langword="null"/> when it may be.</summary>
    string? FindViolation(string tenantId, string userId, string text);
}
