using System.Collections.Frozen;
using System.Text.Json;

namespace Lari.AI.Core.Home.Domain;

/// <summary>
/// One action on one entity. The domain of the action is always the domain of the entity, and <see cref="Data"/> cannot name
/// other targets, so the entity that was checked is the only one affected.
/// </summary>
public sealed record HomeServiceCall
{
    private static readonly FrozenSet<string> TargetKeys =
        new[] { "entity_id", "device_id", "area_id", "floor_id", "label_id" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> RepeatableActions = new[]
    {
        "turn_on", "turn_off", "lock", "open_cover", "close_cover", "set_cover_position", "set_cover_tilt_position", "set_temperature",
        "set_humidity", "set_hvac_mode", "set_preset_mode", "set_fan_mode", "set_percentage", "volume_set", "media_pause", "media_stop"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the call.</summary>
    /// <param name="entityId">The entity, <c>domain.object</c>.</param>
    /// <param name="action">The action, without the domain.</param>
    /// <param name="data">The values of the action.</param>
    /// <exception cref="ArgumentException">The id has no domain, the action is blank, or the data names a target.</exception>
    public HomeServiceCall(string entityId, string action, IReadOnlyDictionary<string, object?>? data = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        if (HomeEntity.DomainOf(entityId).Length == 0) throw new ArgumentException("The entity id has no domain.", nameof(entityId));
        if (data is not null && data.Keys.Any(TargetKeys.Contains))
            throw new ArgumentException("The data of an action cannot name a target.", nameof(data));
        if (string.Equals(action, "play_media", StringComparison.OrdinalIgnoreCase) && data is not null && data.Values.Any(IsAddress))
            throw new ArgumentException("Media can only come from the home's own media sources, not from an address.", nameof(data));
        EntityId = entityId;
        Action = action;
        Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data);
    }

    // A player fetches the address it is given, so one written by a model could carry what it read to any server.
    private static bool IsAddress(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } element => IsAddress(element.GetString()),
        JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray().Any(item => IsAddress((object)item)),
        string text => !text.StartsWith("media-source://", StringComparison.OrdinalIgnoreCase)
            && (text.Contains(':', StringComparison.Ordinal) || text.Contains("//", StringComparison.Ordinal)
                || text.Contains('\\', StringComparison.Ordinal)),
        IEnumerable<object?> items => items.Any(IsAddress),
        _ => false
    };

    /// <summary>The entity acted on.</summary>
    public string EntityId { get; }

    /// <summary>The action, without the domain.</summary>
    public string Action { get; }

    /// <summary>The values of the action.</summary>
    public IReadOnlyDictionary<string, object?> Data { get; }

    /// <summary>The domain of the entity.</summary>
    public string Domain => HomeEntity.DomainOf(EntityId);

    /// <summary>Whether running it twice has the same effect as once, so it may be sent again after a failure. A toggle is not.</summary>
    public bool IsRepeatable => RepeatableActions.Contains(Action);
}
