using Lari.AI.Core.Prompts.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Prompts.Application;

/// <summary>The catalog's replacement of a built-in prompt, when the tenant has one.</summary>
internal static class CorePromptText
{
    public static async ValueTask<string> ResolveAsync(
        IPromptCatalog? catalog, string key, string? tenantId, string builtIn, ILogger? logger, CancellationToken cancellationToken)
    {
        if (catalog is null)
        {
            return builtIn;
        }

        try
        {
            var prompt = await catalog.GetAsync(key, tenantId ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return prompt is { IsEnabled: true } && !string.IsNullOrWhiteSpace(prompt.Content) ? prompt.Content.Trim() : builtIn;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "The prompt {PromptKey} could not be read; the built-in text is used.", key);
            return builtIn;
        }
    }
}
