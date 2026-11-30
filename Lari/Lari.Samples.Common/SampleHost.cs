using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.DependencyInjection;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.Common;

/// <summary>Names the sample host uses by default.</summary>
public static class SampleHostDefaults
{
    /// <summary>The chat client name agents use to reach the scripted client: <c>scripted</c>.</summary>
    public const string ChatClientName = "scripted";

    /// <summary>The tenant id samples use unless they need several: <c>sample-tenant</c>.</summary>
    public const string TenantId = "sample-tenant";
}

/// <summary>Options of <see cref="SampleHostExtensions.AddLariSampleHost"/>. Every member has an offline default.</summary>
public sealed class SampleOptions
{
    /// <summary>
    /// The chat client agents reach under <see cref="ChatClientName"/>. Default: a new empty
    /// <see cref="ScriptedChatClient"/> (a run then fails until a script is added). Pass a real client for real mode.
    /// </summary>
    public IChatClient? ChatClient { get; set; }

    /// <summary>The name an agent definition's <c>chatClientName</c> uses. Default <see cref="SampleHostDefaults.ChatClientName"/>.</summary>
    public string ChatClientName { get; set; } = SampleHostDefaults.ChatClientName;

    /// <summary>The embedding generator. Default: <see cref="DeterministicEmbeddingGenerator"/>.</summary>
    public IEmbeddingGenerator<string, Embedding<float>>? EmbeddingGenerator { get; set; }

    /// <summary>
    /// The vector length of <see cref="EmbeddingGenerator"/>. The host writes it to <c>Rag:EmbeddingDimensions</c> and
    /// <c>Memory:EmbeddingDimensions</c> (unless <see cref="Configuration"/> sets them) because the memory backends are built
    /// for that length and a mismatch makes <c>save_memory</c> fail. Default: 16, the length of
    /// <see cref="DeterministicEmbeddingGenerator"/>; set it whenever you pass another generator.
    /// </summary>
    public int EmbeddingDimensions { get; set; } = 16;

    /// <summary>A clock registered in the container. Services constructed by the container with an optional <see cref="System.TimeProvider"/> parameter receive it; services the library builds with factories may not, so a sample must not assume every timestamp is frozen. Default: not registered (the system clock is used).</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>
    /// The agent workspace folder. Default: a new folder under the system temp directory, so a sample never writes into the
    /// repository.
    /// </summary>
    public string? WorkspaceDirectory { get; set; }

    /// <summary>Extra configuration values (for example <c>Runtime:Limits:MaxIterations</c>) layered over the defaults.</summary>
    public IDictionary<string, string?> Configuration { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
}

/// <summary>Composition helper shared by the example projects.</summary>
public static class SampleHostExtensions
{
    /// <summary>
    /// Registers the in-memory agent runtime and the services around it, the way the reference host
    /// (<c>Lari/Lari.AI.Api/Program.cs</c>, section "Core persistence and services") composes them, without the web layer:
    /// in-memory runtime, memory and RAG catalog stores, the in-memory vector store, tooling, agent support, billing, run
    /// event bus, single-node orchestrator, document services, retrieval services and tenant-aware provider services.
    /// It also registers <see cref="SampleOptions.ChatClient"/> under <see cref="SampleOptions.ChatClientName"/> and the
    /// deterministic embedding generator.
    /// </summary>
    /// <remarks>
    /// This is a convenience for samples, not a library API: a real host reads the reference host to see its composition.
    /// Registrations use <c>TryAdd</c> where the library does, so a sample can register its own stores before calling it.
    /// The service provider should be built with scope validation on, as the reference host does.
    /// </remarks>
    public static IServiceCollection AddLariSampleHost(this IServiceCollection services, SampleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new SampleOptions();

        var workspace = options.WorkspaceDirectory
            ?? Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Agent:WorkingDirectory"] = workspace,
            ["Agent:WorkspaceDirectory"] = workspace,
            ["Runtime:Tools:UploadRetentionHours"] = "1",
            ["Rag:EmbeddingDimensions"] = options.EmbeddingDimensions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Memory:EmbeddingDimensions"] = options.EmbeddingDimensions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            // The keyword index is process-local, which is fine for a single-process sample; the library asks for the opt-in.
            ["Rag:Keyword:AllowProcessLocalIndex"] = "true",
            // A throwaway key per host instance: nothing is persisted, so nothing needs to decrypt it later.
            ["LARI_ENCRYPTION_KEY"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        };
        foreach (var pair in options.Configuration)
        {
            values[pair.Key] = pair.Value;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.TryAddSingleton(configuration);
        services.TryAddSingleton(options);

        services.AddLogging();
        services.TryAddSingleton<ILariAuthorizationService, DefaultAuthorizationService>();
        if (options.TimeProvider is not null)
        {
            services.TryAddSingleton(options.TimeProvider);
        }

        services.AddLariInMemoryCorePersistenceStores();
        services.AddLariInMemoryRuntimeStores();
        services.AddLariInMemoryMemoryDefaults();
        services.AddLariInMemoryFullTextMemoryBackend();
        // Registered after the library's in-memory keyword backend, so it is the one the retrieval services resolve.
        services.AddSingleton<IKeywordRetrievalBackend, LexicalKeywordBackend>();
        services.TryAddSingleton<IModuleRegistry, InMemoryModuleRegistry>();
        services.TryAddSingleton<IProviderStore, InMemoryProviderStore>();
        services.AddLariCorePricingServices();
        services.AddLariModuleGatedRegistries(
            provider => provider.GetRequiredService<InMemoryAgentRegistry>(),
            provider => provider.GetRequiredService<InMemoryRagCatalogStore>());
        services.AddLariInMemoryRunEventBus();
        services.AddLariInMemoryRunCancellationStore();
        services.AddLariSingleNodeRunOrchestrator();

        services.AddLariCoreBillingServices(configuration);
        services.AddLariCoreToolingServices();
        services.AddLariCoreAgentSupportServices();
        // Built from our own configuration: a web host registers its own IConfiguration, which has no key.
        services.TryAddSingleton<ISecretEncryptionService>(_ => new AesEncryptionService(configuration));
        services.AddLariCoreSecretServices();
        services.AddLariAgentOrchestration();
        services.AddLariAgentExecutionRuntime(configuration);
        services.AddLariCoreIntegrationManagementServices(configuration);
        services.AddPrompts();
        services.AddSkills();

        services.AddLariDocumentServices();
        services.AddLariCoreMemoryRetrievalServices(configuration);
        services.AddLariInMemoryVectorStore();
        services.AddSingleton<IVectorStore>(provider => provider.GetRequiredService<InMemoryVectorStore>());

        var chatClient = options.ChatClient ?? new ScriptedChatClient();
        if (chatClient is ScriptedChatClient scripted)
        {
            services.TryAddSingleton(scripted);
        }

        services.AddSingleton<IChatClientProvider>(new ScriptedChatClientProvider(chatClient, options.ChatClientName));
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            options.EmbeddingGenerator ?? new DeterministicEmbeddingGenerator());
        services.AddLariTenantAwareProviderServices();
        return services;
    }

    /// <summary>
    /// Turns modules on for a tenant. The host gates agents, tools and catalogs by tenant module enablement, as the
    /// reference host does, and every module starts disabled. Call this once after building the provider, before
    /// registering agents: it enables <see cref="SampleHostDefaults.ChatClientName"/> (the scripted client) plus any
    /// <paramref name="extraModules"/> the sample uses, for example the module names of tools or retrieval stores.
    /// </summary>
    /// <param name="provider">The provider built from a collection that called <see cref="AddLariSampleHost"/>.</param>
    /// <param name="tenantId">The tenant to enable the modules for.</param>
    /// <param name="extraModules">Further module names (any case).</param>
    public static async Task EnableSampleModulesAsync(
        this IServiceProvider provider,
        string tenantId = SampleHostDefaults.TenantId,
        params string[] extraModules)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var store = provider.GetRequiredService<IModuleEnablementStore>();
        var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
        var names = extraModules.Prepend((provider.GetService<SampleOptions>()?.ChatClientName ?? SampleHostDefaults.ChatClientName));
        foreach (var name in names.Select(name => name.ToLowerInvariant()).Distinct())
        {
            await store.UpsertAsync(
                new ModuleEnablementRecord(tenantId, name, true, clock.GetUtcNow(), "sample-host")).ConfigureAwait(false);
        }
    }
}
