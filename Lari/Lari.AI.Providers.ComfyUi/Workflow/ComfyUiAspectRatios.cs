using System.Globalization;
using Lari.AI.Providers.ComfyUi.Configuration;

namespace Lari.AI.Providers.ComfyUi.Workflow;

/// <summary>Maps the aspect ratio of a request to the native size of the model.</summary>
public static class ComfyUiAspectRatios
{
    /// <summary>
    /// Returns the size for <paramref name="aspectRatio"/>, or the configured default size when the request names none.
    /// A ratio that has no entry is refused with <see cref="ArgumentException"/>; it is never approximated.
    /// </summary>
    public static (int Width, int Height) Resolve(string? aspectRatio, ComfyUiOptions options)
    {
        if (string.IsNullOrWhiteSpace(aspectRatio))
        {
            return (options.Width, options.Height);
        }

        return options.AspectRatioSizes.TryGetValue(aspectRatio.Trim(), out var size)
            ? size
            : throw new ArgumentException(
                $"The aspect ratio '{Clip(aspectRatio)}' has no size configured for ComfyUI.", nameof(aspectRatio));
    }

    /// <summary>Parses <c>16:9=1344x768,9:16=768x1344</c>; entries that do not parse are ignored.</summary>
    public static IReadOnlyDictionary<string, (int Width, int Height)> Parse(string? value)
    {
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var entry in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            var size = parts.Length == 2 ? parts[1].Split('x', 2, StringSplitOptions.TrimEntries) : [];
            if (size.Length == 2
                && int.TryParse(size[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                && int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height))
            {
                result[parts[0]] = (width, height);
            }
        }

        return result.Count == 0 ? ComfyUiOptions.DefaultAspectRatioSizes : result;
    }

    private static string Clip(string value) => value.Length <= 20 ? value : value[..20];
}
