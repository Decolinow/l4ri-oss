using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Builds the service collection of the real host (<c>Program</c>) with MongoDB configured and checks which persistence
/// ports resolve to MongoDB. Nothing connects: the collection is captured while the host is being built and the
/// build is stopped there.
/// </summary>
public sealed class CoreApiMongoHostCompositionTests
{
    /// <summary>
    /// Ports of <c>Lari.AI.Core</c> that stay process-local in the reference host even with MongoDB configured. Each
    /// is documented under "What MongoDB does not hold" in Lari/Lari.AI.Api/README.md; a new in-memory port must be
    /// added here on purpose, never by accident.
    /// </summary>
    private static readonly string[] InMemoryByDesign =
    [
        "IRunCancellationStore",
        "IRagImportSettingsStore",
        "IGraphDocumentStore",
        "ISkillActivationStore",
        // Not application data: the registry of wired module descriptors (rebuilt from the host at every start), the
        // status report's provider list (provider keys live in module configuration and secrets), and the vector
        // store, which Qdrant or the in-memory store provide according to the RAG backends, not to the persistence.
        "IModuleRegistry",
        "IPermissionCatalog",
        "IProviderStore",
        "IVectorStore",
        // The original files of knowledge documents go to the configured object storage, not to the database.
        "IRagSourceFileStore"
    ];

    private sealed class CompositionCaptured : Exception;

    internal static IServiceCollection CaptureHostServices(IReadOnlyDictionary<string, string?> settings)
    {
        IServiceCollection? captured = null;
        using var factory = new CoreApiFactory
        {
            Settings = settings,
            TestServiceConfiguration = services =>
            {
                captured = services;
                throw new CompositionCaptured();
            }
        };

        try
        {
            using var client = factory.CreateClient();
        }
        catch (Exception)
        {
            // The sentinel (possibly wrapped by the host builder) stops the build once the services are captured.
        }

        return captured ?? throw new InvalidOperationException("The host did not reach service configuration.");
    }

    [Fact]
    public void FullHost_WithMongo_ResolvesEveryPersistencePortToMongoExceptTheDocumentedOnes()
    {
        var services = CaptureHostServices(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Mongo"] = "mongodb://lari:pw@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500",
            ["Lari:Persistence:Mongo:Required"] = "true"
        });
        using var provider = services.BuildServiceProvider();

        var ports = services
            .Select(descriptor => descriptor.ServiceType)
            .Where(type => type.IsInterface
                && !type.IsGenericType
                && type.Assembly == typeof(IUserAccessStore).Assembly
                && type.Namespace!.EndsWith(".Ports", StringComparison.Ordinal)
                && (type.Name.EndsWith("Store", StringComparison.Ordinal)
                    || type.Name.EndsWith("Catalog", StringComparison.Ordinal)
                    || type.Name.EndsWith("Registry", StringComparison.Ordinal)))
            .Distinct()
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.True(ports.Length > 30, $"Expected the persistence ports to be discovered, got {ports.Length}.");

        var report = ports
            .Select(port => (Port: port.Name, Implementation: provider.GetService(port) is Lari.AI.Runtime.Identity.Caching.IInvalidatingStoreDecorator decorated ? decorated.InnerStore.GetType() : provider.GetService(port)?.GetType()))
            .ToArray();
        var nonMongo = report
            .Where(entry => entry.Implementation is not null
                && !(entry.Implementation.Namespace ?? string.Empty).StartsWith("Lari.AI.Persistence.MongoDB", StringComparison.Ordinal)
                && !entry.Implementation.Name.Contains("Gated", StringComparison.Ordinal)
                && !entry.Implementation.Name.Contains("Overlay", StringComparison.Ordinal)
                // The module stores sit behind the short read cache; the wrapped store is asserted in CoreApiModuleStoreCachingTests.
                && !entry.Implementation.Name.StartsWith("CachingModule", StringComparison.Ordinal)
                // The budget hold store is the MongoDB store behind the process-local failover wrapper (checked below).
                && !entry.Implementation.Name.StartsWith("Failover", StringComparison.Ordinal)
                && !entry.Implementation.Name.StartsWith("BuiltIn", StringComparison.Ordinal))
            .Select(entry => $"{entry.Port} -> {entry.Implementation!.FullName}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        var unexpected = nonMongo
            .Where(line => !InMemoryByDesign.Any(name => line.StartsWith(name + " ", StringComparison.Ordinal)))
            .ToArray();
        Assert.True(unexpected.Length == 0, "Ports not on MongoDB and not documented:\n" + string.Join("\n", unexpected));

        // The budget holds are kept in MongoDB behind the failover wrapper.
        Assert.Equal(
            "Lari.AI.Persistence.MongoDB.Billing",
            provider.GetRequiredKeyedService<Lari.AI.Core.Billing.Ports.IBudgetReservationStore>("lari.budget-holds.shared").GetType().Namespace);

        // One "fulltext" memory backend, the MongoDB one: a second (in-memory) backend would store every memory twice.
        var memoryBackends = provider.GetServices<Lari.AI.Core.Memory.Ports.IMemoryBackend>().ToArray();
        var memoryBackend = Assert.Single(memoryBackends, backend => backend.BackendName == "fulltext");
        Assert.Equal("Lari.AI.Persistence.MongoDB.Memory", memoryBackend.GetType().Namespace);
        // The module gates wrap the Mongo agent registry and RAG catalog instead of replacing them.
        Assert.Contains("Mongo", ModuleGatedInner(provider.GetRequiredService<Lari.AI.Core.Agents.Ports.IAgentRegistry>()), StringComparison.Ordinal);
    }

    private static string ModuleGatedInner(object gated)
    {
        // The overlay (host agent customizations) wraps the module gate, which wraps the Mongo registry.
        while (gated.GetType().Name == "AgentOverlayRegistry")
        {
            gated = gated.GetType()
                .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Select(field => field.GetValue(gated))
                .First(value => value is Lari.AI.Core.Agents.Ports.IAgentRegistry)!;
        }

        var inner = gated.GetType()
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Select(field => field.GetValue(gated)?.GetType().Name)
            .FirstOrDefault(name => name is not null && name.EndsWith("AgentRegistry", StringComparison.Ordinal));
        return inner ?? gated.GetType().Name;
    }
}
