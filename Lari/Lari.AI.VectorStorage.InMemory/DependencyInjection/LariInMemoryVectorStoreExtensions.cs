using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.VectorStorage.InMemory.DependencyInjection;

/// <summary>Registers the in-memory vector store module.</summary>
public static class LariInMemoryVectorStoreExtensions
{
    /// <summary>
    /// Registers the in-memory vector store as a second, switchable
    /// <see cref="ModuleCategory.VectorStorage"/> module — mirrors <c>AddLariQdrantVectorStore</c>'s shape
    /// (<see cref="ModuleDescriptor"/> + <see cref="IVectorStoreFactory"/>)
    /// but deliberately does <em>not</em>
    /// also register itself as the host-wide default <see cref="IVectorStore"/>
    /// — that role stays with whichever module the host wires eagerly
    /// (Qdrant today), so adding this package is additive and doesn't change
    /// default behavior. A tenant routes to it when no persistent vector module is enabled for it, or by choosing it
    /// (<c>PUT api/admin/modules/active-vector-store</c> or a backend binding).
    /// </summary>
    public static IServiceCollection AddLariInMemoryVectorStore(this IServiceCollection services)
    {
        services.AddSingleton<InMemoryVectorStore>();
        services.AddSingleton(new ModuleDescriptor(
            "in-memory-vector",
            ModuleCategory.VectorStorage,
            "In-Memory Vector Store",
            "No external service required — data lives in process memory and is lost on restart. Useful for local dev and proving the tenant vector-store switching path.")
        {
            IsProcessLocal = true,

            // ModuleParameterResolver/TenantAwareVectorStoreResolver.ResolveAsync
            // falls back to the host-wide default store whenever a module
            // resolves to zero config values — a module with no
            // declared parameters at all would never clear that bar and could
            // never actually become the tenant's active store. This
            // parameter isn't read by InMemoryVectorStoreFactory; it exists
            // purely so a DefaultValue always resolves to at least one entry.
            Parameters =
            [
                new ModuleParameterDefinition(
                    "Mode", "Mode",
                    "Fixed in-process storage mode — nothing to configure.",
                    IsRequired: false, IsSecret: false, DefaultValue: "in-process") { Type = ModuleParameterType.Enum, AllowedValues = [new("in-process")] }
            ]
        });

        services.AddSingleton<IVectorStoreFactory, InMemoryVectorStoreFactory>();

        return services;
    }
}
