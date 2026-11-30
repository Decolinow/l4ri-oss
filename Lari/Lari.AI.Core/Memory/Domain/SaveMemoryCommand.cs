namespace Lari.AI.Core.Memory.Domain;

/// <summary>What <see cref="Ports.IMemoryService.SaveAsync"/> stores. Text fields are trimmed and bounded by the service; see the parameters for the limits.</summary>
/// <param name="Content">The memory text. Required, at most 4000 characters.</param>
/// <param name="SessionId">The session it is saved from. Required, at most 128 characters.</param>
/// <param name="RunId">The run it is saved from. Required, at most 128 characters.</param>
/// <param name="Category">A short free-text label. Required, at most 64 characters.</param>
/// <param name="Importance">Importance from 1 (minor) to 5 (critical); a value outside the range is rejected.</param>
/// <param name="Reason">Why the memory is worth keeping. Required, at most 500 characters.</param>
public sealed record SaveMemoryCommand(
    string Content,
    string SessionId,
    string RunId,
    string Category,
    int Importance,
    string Reason)
{
    /// <summary>
    /// When set, the memory id is derived from the tenant, the user and this key, so a retried call of the same
    /// operation replaces its earlier memory instead of adding a second one.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>A few short labels (at most 8, 2 to 32 characters each, folded to lower case with dashes) such as the project or the topic.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
}
