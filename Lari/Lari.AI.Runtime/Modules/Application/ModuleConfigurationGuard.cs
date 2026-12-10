using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Turns the failure of a provider factory that has no value for a required setting into a message the operator can act on. A
/// factory reads its settings with an indexer, so a missing key used to fail with a bare <see cref="KeyNotFoundException"/>
/// ("The given key 'ApiKey' was not present in the dictionary"). Only a failed construction is translated, and only when the module
/// declares a required parameter (without a default) that has no value: a factory that tolerates the gap (one that falls back to
/// a key the host gave in code) is never refused, and any other failure keeps its own error.
/// </summary>
public static class ModuleConfigurationGuard
{
    /// <summary>Builds the client; a construction failure with a required parameter missing becomes <see cref="ModuleNotConfiguredException"/>.</summary>
    /// <exception cref="ModuleNotConfiguredException">The factory failed and a required parameter has no value.</exception>
    public static T Create<T>(ModuleDescriptor? descriptor, string moduleName, IReadOnlyDictionary<string, string> config, Func<T> create)
    {
        try
        {
            return create();
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or InvalidOperationException or LariException
            && exception is not ModuleNotConfiguredException)
        {
            var missing = MissingRequired(descriptor, config);
            if (missing.Count == 0)
            {
                throw;
            }

            throw new ModuleNotConfiguredException(moduleName, missing, exception);
        }
    }

    /// <summary>The required parameters of the module that resolved to no value and have no default.</summary>
    public static IReadOnlyList<string> MissingRequired(ModuleDescriptor? descriptor, IReadOnlyDictionary<string, string> config)
    {
        if (descriptor is null)
        {
            return [];
        }

        return descriptor.Parameters
            .Where(parameter => parameter.IsRequired
                && string.IsNullOrWhiteSpace(parameter.DefaultValue)
                && !(config.TryGetValue(parameter.Name, out var value) && !string.IsNullOrWhiteSpace(value)))
            .Select(parameter => parameter.Name)
            .ToArray();
    }
}
