namespace Lari.AI.Core.Status.Domain;

/// <summary>
/// What one contributor reports. <paramref name="Data"/> is a typed value that carries no secret; the service places it in the
/// answer by <paramref name="Key"/>.
/// </summary>
public sealed record StatusSection(
    string Key,
    StatusSeverity Severity,
    string? Summary,
    object Data,
    IReadOnlyList<StatusAttentionItem> Attention);
