using Microsoft.Extensions.Options;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Fails host startup for a streaming route whose <see cref="SinkRouteOptions.MetadataFilters"/> cannot match anything
/// meaningful: an unsupported key, an empty value, or two keys that differ only in case. Messages name the route and
/// the key, never the filter value.
/// </summary>
public sealed class StreamingOptionsValidator : IValidateOptions<StreamingOptions>
{
    /// <summary>Checks the metadata filters of every route.</summary>
    /// <param name="name">Name of the options instance; not used.</param>
    /// <param name="options">The options to validate.</param>
    /// <returns>Success, or a failure with one message per unsupported key, repeated key or empty value.</returns>
    public ValidateOptionsResult Validate(string? name, StreamingOptions options)
    {
        var errors = new List<string>();
        foreach (var route in options.Routes)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in route.MetadataFilters)
            {
                if (!EventMetadataFilter.SupportedKeys.Contains(key))
                {
                    errors.Add(
                        $"Streaming route '{route.SinkName}' has the unsupported metadata filter key '{key}'. " +
                        $"Supported keys: {string.Join(", ", EventMetadataFilter.SupportedKeyNames)}.");
                    continue;
                }

                if (!seen.Add(key))
                {
                    errors.Add(
                        $"Streaming route '{route.SinkName}' declares the metadata filter key '{key}' more than once " +
                        "(keys are compared case-insensitively).");
                }

                if (EventMetadataFilter.SplitValues(value).Any(string.IsNullOrEmpty))
                {
                    errors.Add(
                        $"Streaming route '{route.SinkName}' has an empty value (or an empty list entry) for the " +
                        $"metadata filter key '{key}'.");
                }
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
