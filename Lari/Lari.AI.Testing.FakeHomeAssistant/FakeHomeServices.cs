using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Lari.AI.Testing.FakeHomeAssistant;

/// <summary>Which actions the fake knows and what each one does to an entity.</summary>
internal static class FakeHomeServices
{
    private static readonly FrozenDictionary<string, string[]> Known = new Dictionary<string, string[]>
    {
        ["light"] = ["turn_on", "turn_off", "toggle"],
        ["switch"] = ["turn_on", "turn_off", "toggle"],
        ["fan"] = ["turn_on", "turn_off", "toggle", "set_percentage", "set_preset_mode", "set_direction", "oscillate", "increase_speed", "decrease_speed"],
        ["media_player"] = ["turn_on", "turn_off", "toggle", "volume_up", "volume_down", "volume_set", "volume_mute", "media_play", "media_pause",
            "media_play_pause", "media_stop", "media_next_track", "media_previous_track", "media_seek", "select_source", "select_sound_mode",
            "play_media", "shuffle_set", "repeat_set"],
        ["scene"] = ["turn_on"],
        ["climate"] = ["turn_on", "turn_off", "toggle", "set_temperature", "set_humidity", "set_hvac_mode", "set_preset_mode", "set_fan_mode", "set_swing_mode"],
        ["cover"] = ["open_cover", "close_cover", "stop_cover", "toggle", "set_cover_position", "open_cover_tilt", "close_cover_tilt",
            "stop_cover_tilt", "toggle_cover_tilt", "set_cover_tilt_position"],
        ["vacuum"] = ["start", "pause", "stop", "return_to_base", "clean_spot", "locate", "set_fan_speed"],
        ["water_heater"] = ["turn_on", "turn_off", "set_temperature", "set_operation_mode", "set_away_mode"],
        ["humidifier"] = ["turn_on", "turn_off", "toggle", "set_humidity", "set_mode"],
        ["lock"] = ["lock", "unlock", "open"],
        ["alarm_control_panel"] = ["alarm_disarm", "alarm_arm_home", "alarm_arm_away", "alarm_arm_night", "alarm_trigger"],
        ["camera"] = ["turn_on", "turn_off", "snapshot"],
        ["siren"] = ["turn_on", "turn_off", "toggle"],
        ["valve"] = ["open_valve", "close_valve", "stop_valve", "toggle", "set_valve_position"],
        ["script"] = ["turn_on", "turn_off", "toggle"],
        ["automation"] = ["turn_on", "turn_off", "toggle", "trigger"],
        ["weather"] = ["get_forecasts"]
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool Exists(string domain, string service)
        => Known.TryGetValue(domain, out var services) && services.Contains(service, StringComparer.Ordinal);

    /// <summary>Whether the action only returns data, so it must be asked for the response.</summary>
    public static bool ReturnsData(string domain, string service) => domain == "weather" && service == "get_forecasts";

    public static JsonObject Response(IReadOnlyList<string> entityIds)
    {
        var response = new JsonObject();
        foreach (var entityId in entityIds)
        {
            response[entityId] = new JsonObject
            {
                ["forecast"] = new JsonArray(new JsonObject { ["condition"] = "sunny", ["temperature"] = 28 })
            };
        }

        return response;
    }

    /// <summary>The state and attributes of the entity after the action.</summary>
    public static (string State, JsonObject Attributes) Apply(FakeHomeEntity entity, string service, JsonObject data)
    {
        var attributes = (JsonObject)entity.Attributes.DeepClone();
        foreach (var (key, value) in data) attributes[key] = value?.DeepClone();
        var state = service switch
        {
            "turn_on" => entity.Domain switch
            {
                "scene" => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                "climate" => "cool",
                _ => "on"
            },
            "turn_off" => "off",
            "toggle" => entity.State switch
            {
                "open" => "closed",
                "closed" => "open",
                "off" => "on",
                _ => "off"
            },
            "open_cover" or "open_valve" or "open" => "open",
            "close_cover" or "close_valve" => "closed",
            "lock" => "locked",
            "unlock" => "unlocked",
            "start" => "cleaning",
            "pause" => "paused",
            "stop" => "idle",
            "return_to_base" => "returning",
            "media_play" => "playing",
            "media_pause" => "paused",
            "media_stop" => "idle",
            "set_hvac_mode" => data["hvac_mode"]?.ToString() ?? entity.State,
            "alarm_disarm" => "disarmed",
            "alarm_arm_home" => "armed_home",
            "alarm_arm_away" => "armed_away",
            "alarm_arm_night" => "armed_night",
            "alarm_trigger" => "triggered",
            _ => entity.State
        };
        return (state, attributes);
    }
}
