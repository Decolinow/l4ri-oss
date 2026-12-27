using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Skills.Markdown;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Skills.Application;
using Lari.AI.Runtime.Skills.Infrastructure;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the skill services.</summary>
public static class SkillServiceExtensions
{
    /// <summary>Name of the skills module.</summary>
    public const string ModuleName = "skills";

    /// <summary>
    /// Registers the skill catalog and per-run activation store. Persistence
    /// adapters may register <see cref="ISkillCatalog"/> before this method;
    /// the in-memory fallback is added only when no adapter exists.
    /// <see cref="ISkillActivationStore"/> uses an in-memory fallback; hosts
    /// that coordinate runs across nodes can replace it with a distributed
    /// implementation after calling this method.
    /// </summary>
    public static IServiceCollection AddSkills(this IServiceCollection services)
    {
        var existingCatalog = services.LastOrDefault(
            descriptor => descriptor.ServiceType == typeof(ISkillCatalog));
        if (existingCatalog is null)
        {
            services.AddSingleton<ISkillCatalog>(
                _ => new InMemorySkillCatalog(BuiltInSkillDefinitions.All()));
        }
        else
        {
            // Persistence adapters register the concrete store as well as the
            // interface. Capture that descriptor before replacing the interface
            // registration so built-ins remain available on Mongo/other stores.
            services.Remove(existingCatalog);
            services.AddSingleton<ISkillCatalog>(serviceProvider =>
                new BuiltInSkillCatalog(
                    ResolveCatalog(serviceProvider, existingCatalog),
                    BuiltInSkillDefinitions.All()));
        }
        services.TryAddSingleton<ISkillActivationStore, InMemorySkillActivationStore>();
        services.TryAddSingleton<ISkillMarkdownCodec, SkillMarkdownCodec>();
        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Skills,
            "Skill Catalog",
            "Agent-associable skills of the organization with progressive tool disclosure.")
        {
            Collections =
            [
                new ModuleCollectionRequirement(
                    "skills",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("Key")],
                            IsUnique: true),
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("OwnerModule"), new ModuleIndexField("Key")])
                    ])
            ]
        });
        return services;
    }

    private static ISkillCatalog ResolveCatalog(
        IServiceProvider serviceProvider,
        ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is ISkillCatalog instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (ISkillCatalog)descriptor.ImplementationFactory(serviceProvider)!;
        }

        if (descriptor.ImplementationType is not null)
        {
            return (ISkillCatalog)ActivatorUtilities.GetServiceOrCreateInstance(
                serviceProvider,
                descriptor.ImplementationType);
        }

        throw new InvalidOperationException("The registered skill catalog has no resolvable implementation.");
    }
}
