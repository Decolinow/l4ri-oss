using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Prompts.Ports;

namespace Lari.AI.Runtime.Prompts.Application;

/// <summary>Adds the default prompts the tenant lacks when the prompts module is enabled.</summary>
public sealed class PromptsModuleActivationHandler(IPromptCatalog promptCatalog) : IModuleActivationHandler
{
    /// <summary>Key of the prompts module.</summary>
    public const string ModuleKey = "prompts";

    /// <inheritdoc />
    public string ModuleName => ModuleKey;

    /// <inheritdoc />
    public async Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
    {
        foreach (var prompt in PromptModuleSeeds.All(tenantId))
        {
            if (await promptCatalog.GetAsync(prompt.Key, tenantId, cancellationToken).ConfigureAwait(false) is null)
            {
                await promptCatalog.UpsertAsync(prompt, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
