using System.Collections.Frozen;

namespace Lari.AI.Core.Home.Domain;

/// <summary>
/// Gives the risk class of an action from the domain of the entity, its device class and the action. Whatever has no rule is
/// <see cref="HomeRiskClass.High"/>. The arguments are compared ignoring letter case.
/// </summary>
public static class HomeRiskClassifier
{
    private static readonly FrozenDictionary<string, FrozenSet<string>> LowActions = Table(
        ("light", ["turn_on", "turn_off", "toggle"]),
        ("fan", ["turn_on", "turn_off", "toggle", "set_percentage", "set_preset_mode", "set_direction", "oscillate", "increase_speed", "decrease_speed"]),
        ("media_player", ["turn_on", "turn_off", "toggle", "volume_up", "volume_down", "volume_set", "volume_mute", "media_play", "media_pause",
            "media_play_pause", "media_stop", "media_next_track", "media_previous_track", "media_seek", "select_source", "select_sound_mode",
            "play_media", "shuffle_set", "repeat_set"]),
        ("scene", ["turn_on"]));

    private static readonly FrozenDictionary<string, FrozenSet<string>> MediumActions = Table(
        ("climate", ["turn_on", "turn_off", "toggle", "set_temperature", "set_humidity", "set_hvac_mode", "set_preset_mode", "set_fan_mode", "set_swing_mode"]),
        ("cover", ["open_cover", "close_cover", "stop_cover", "toggle", "set_cover_position", "open_cover_tilt", "close_cover_tilt",
            "stop_cover_tilt", "toggle_cover_tilt", "set_cover_tilt_position"]),
        ("vacuum", ["start", "pause", "stop", "return_to_base", "clean_spot", "locate", "set_fan_speed"]),
        ("water_heater", ["turn_on", "turn_off", "set_temperature", "set_operation_mode", "set_away_mode"]),
        ("humidifier", ["turn_on", "turn_off", "toggle", "set_humidity", "set_mode"]),
        ("lock", ["lock"]),
        // A relay may be wired to anything, so it is low only where an administrator marked it so.
        ("switch", ["turn_on", "turn_off", "toggle"]));

    private static readonly FrozenSet<string> OrdinarySwitchClasses = Set("switch", "outlet");

    // A cover that does not say what it is may be a garage door or a gate, so only these count as ordinary.
    private static readonly FrozenSet<string> OrdinaryCoverClasses = Set("awning", "blind", "curtain", "damper", "shade", "shutter", "window");

    private static readonly FrozenSet<string> ReadOnlyDomains = Set("sensor", "binary_sensor", "air_quality", "weather", "sun", "person", "device_tracker", "zone");

    private static readonly FrozenSet<string> PresenceDomains = Set("person", "device_tracker", "zone");

    // Entries, messages and map alerts: acting on them is writing in the family's name, so Lari only looks.
    private static readonly FrozenSet<string> ReadOnlyByDefaultDomains = Set("calendar", "notify", "geo_location");

    /// <summary>The class of running <paramref name="action"/> (for example <c>turn_on</c>) on an entity.</summary>
    /// <param name="domain">The domain of the entity, for example <c>light</c>.</param>
    /// <param name="deviceClass">The device class of the entity, when it has one.</param>
    /// <param name="action">The action, without the domain.</param>
    public static HomeRiskClass Classify(string domain, string? deviceClass, string action)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(action);
        if (!IsOrdinary(domain, deviceClass)) return HomeRiskClass.High;
        if (LowActions.TryGetValue(domain, out var low) && low.Contains(action)) return HomeRiskClass.Low;
        return MediumActions.TryGetValue(domain, out var medium) && medium.Contains(action) ? HomeRiskClass.Medium : HomeRiskClass.High;
    }

    /// <summary>
    /// The most dangerous class the entity can reach, for lists: <see cref="HomeRiskClass.Read"/> for entities that only report,
    /// <see cref="HomeRiskClass.High"/> for a lock (it can be unlocked). The class of one call is <see cref="Classify"/>.
    /// </summary>
    /// <param name="domain">The domain of the entity.</param>
    /// <param name="deviceClass">The device class of the entity, when it has one.</param>
    public static HomeRiskClass ClassifyEntity(string domain, string? deviceClass)
    {
        ArgumentNullException.ThrowIfNull(domain);
        if (ReadOnlyDomains.Contains(domain)) return HomeRiskClass.Read;
        if (!IsOrdinary(domain, deviceClass) || string.Equals(domain, "lock", StringComparison.OrdinalIgnoreCase)) return HomeRiskClass.High;
        if (LowActions.ContainsKey(domain)) return HomeRiskClass.Low;
        return MediumActions.ContainsKey(domain) ? HomeRiskClass.Medium : HomeRiskClass.High;
    }

    /// <summary>
    /// Whether Lari only reads entities of this domain: no action runs on them, with or without an approval. A scene that holds one
    /// is still judged by <see cref="ClassifyEntity"/>.
    /// </summary>
    public static bool IsReadOnlyByDefault(string domain) => ReadOnlyByDefaultDomains.Contains(domain);

    /// <summary>Whether the domain reports where people are. Such entities are not granted by default.</summary>
    public static bool IsPresence(string domain) => PresenceDomains.Contains(domain);

    private static bool IsOrdinary(string domain, string? deviceClass)
    {
        if (string.Equals(domain, "switch", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrEmpty(deviceClass) || OrdinarySwitchClasses.Contains(deviceClass);
        if (string.Equals(domain, "cover", StringComparison.OrdinalIgnoreCase))
            return deviceClass is not null && OrdinaryCoverClasses.Contains(deviceClass);
        return true;
    }

    private static FrozenSet<string> Set(params string[] values) => values.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static FrozenDictionary<string, FrozenSet<string>> Table(params (string Domain, string[] Actions)[] rows)
        => rows.ToFrozenDictionary(row => row.Domain, row => Set(row.Actions), StringComparer.OrdinalIgnoreCase);
}
