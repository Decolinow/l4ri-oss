using System.Globalization;
using Lari.AI.Providers.ComfyUi.Configuration;

namespace Lari.AI.Providers.ComfyUi.Workflow;

/// <summary>Maps the aspect ratio of a request to the native size of the model.</summary>
public static class ComfyUiAspectRatios
{
    /// <summary>
    /// Returns the size for <paramref name="aspectRatio"/>, or the configured default size when the request names none.
    /// A ratio that has no entry uses the nearest configured one; a value that is not a ratio is refused with
    /// <see cref="ArgumentException"/>.
    /// </summary>
    public static (int Width, int Height) Resolve(string? aspectRatio, ComfyUiOptions options)
        => ResolveWithNote(aspectRatio, options).Size;

    /// <summary>Like <see cref="Resolve"/>, and also returns a note when the nearest configured ratio replaced the one asked for.</summary>
    public static ((int Width, int Height) Size, string? Note) ResolveWithNote(string? aspectRatio, ComfyUiOptions options)
    {
        if (string.IsNullOrWhiteSpace(aspectRatio))
        {
            return ((options.Width, options.Height), null);
        }

        var key = aspectRatio.Trim();
        if (options.AspectRatioSizes.TryGetValue(key, out var size))
        {
            return (size, null);
        }

        if (TryRatio(key, out var wanted))
        {
            string? best = null;
            var bestDistance = double.MaxValue;
            foreach (var candidate in options.AspectRatioSizes.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (TryRatio(candidate, out var value) && Math.Abs(Math.Log(value / wanted)) < bestDistance)
                {
                    best = candidate;
                    bestDistance = Math.Abs(Math.Log(value / wanted));
                }
            }

            if (best is not null)
            {
                return (options.AspectRatioSizes[best], $"The aspect ratio '{Clip(key)}' is not configured for ComfyUI; the nearest one, '{best}', was used.");
            }
        }

        throw new ArgumentException($"The aspect ratio '{Clip(aspectRatio)}' has no size configured for ComfyUI.", nameof(aspectRatio));
    }

    private static bool TryRatio(string text, out double ratio)
    {
        ratio = 0;
        var parts = text.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0 && double.IsFinite(w) && double.IsFinite(h))
        {
            ratio = w / h;
            return true;
        }

        return false;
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
