using Lari.AI.Core.Shared.Errors;
using System.Globalization;

namespace Lari.AI.Providers.ElevenLabs.Configuration;

/// <summary>Typed reads over the string dictionary a tenant-aware provider hands to a factory.</summary>
internal static class ModuleConfigReader
{
    public static string Required(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new LariException(LariErrorCategory.InvalidRequest, $"The ElevenLabs module requires the '{key}' parameter.");

    public static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    public static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : fallback;

    public static int NonNegative(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0
                ? parsed
                : fallback;

    public static long PositiveLong(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : fallback;

    public static double Number(IReadOnlyDictionary<string, string> config, string key, double fallback)
        => config.TryGetValue(key, out var value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;

    public static bool Flag(IReadOnlyDictionary<string, string> config, string key, bool fallback)
        => config.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed) ? parsed : fallback;

    public static IReadOnlyList<string> List(
        IReadOnlyDictionary<string, string> config, string key, IReadOnlyList<string> fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : fallback;
}
