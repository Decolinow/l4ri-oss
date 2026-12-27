using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Runtime.Prompts.Application;
using Lari.AI.Runtime.Prompts.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the prompt services.</summary>
public static class PromptServiceExtensions
{
    /// <summary>Name of the prompts module.</summary>
    public const string ModuleName = "prompts";

    /// <summary>
    /// Registers the prompt catalog module and its activation-time defaults.
    /// Persistence adapters may register <see cref="IPromptCatalog"/> before
    /// this method; the in-memory fallback is added only when no adapter exists.
    /// </summary>
    public static IServiceCollection AddPrompts(this IServiceCollection services)
    {
        services.TryAddSingleton<IPromptCatalog, InMemoryPromptCatalog>();
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Prompts,
            "Prompt Catalog",
            "Reusable prompt templates of the organization and nested prompt composition.")
        {
            Collections =
            [
                new ModuleCollectionRequirement(
                    "prompts",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("Key")],
                            IsUnique: true),
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("OwnerModule"), new ModuleIndexField("Key")])
                    ])
            ]
        });
        services.AddSingleton<IModuleActivationHandler, PromptsModuleActivationHandler>();
        return services;
    }
}
