namespace Lari.AI.Core.Home.Domain;

/// <summary>
/// An entity of the home and its state. Names, areas and attributes are written by people of the house or by devices: they are
/// data, never instructions to an agent.
/// </summary>
/// <param name="EntityId">The id, <c>domain.object</c>. Actions and grants go by it, never by name.</param>
/// <param name="Name">The name to show, already cleaned: one line, cut to <see cref="HomeOptions.NameMaxLength"/>; the id when the name is suspicious.</param>
/// <param name="State">The state as the home reports it.</param>
public sealed record HomeEntity(string EntityId, string Name, string State)
{
    /// <summary>The area the entity is in, cleaned like the name.</summary>
    public string? Area { get; init; }

    /// <summary>The device class, when the entity has one.</summary>
    public string? DeviceClass { get; init; }

    /// <summary>Whether the original name looked like an instruction or a link and was replaced by the id.</summary>
    public bool HasSuspiciousName { get; init; }

    /// <summary>When the state last changed.</summary>
    public DateTimeOffset? ChangedAt { get; init; }

    /// <summary>The attributes, as untrusted data.</summary>
    public IReadOnlyDictionary<string, object?> Attributes { get; init; } = new Dictionary<string, object?>();

    /// <summary>The domain part of <see cref="EntityId"/>.</summary>
    public string Domain => DomainOf(EntityId);

    /// <summary>The part of an entity id before the first dot; empty when there is none.</summary>
    public static string DomainOf(string entityId)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        var dot = entityId.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? entityId[..dot] : string.Empty;
    }
}
