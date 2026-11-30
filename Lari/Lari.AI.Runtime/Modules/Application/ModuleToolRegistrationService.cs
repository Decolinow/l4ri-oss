using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tools;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>Registers the tools that the module tool providers supply.</summary>
public sealed class ModuleToolRegistrar
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ModuleToolRegistrar> _logger;

    /// <summary>Creates the registrar.</summary>
    public ModuleToolRegistrar(
        IServiceProvider serviceProvider,
        ILogger<ModuleToolRegistrar> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>Registers the tools of every provider.</summary>
    public async Task RegisterAllAsync(CancellationToken cancellationToken = default)
    {
        var registry = _serviceProvider.GetRequiredService<InMemoryToolRegistry>();
        var providers = _serviceProvider
            .GetServices<IModuleToolProvider>()
            .ToArray();

        foreach (var provider in providers)
        {
            await RegisterToolsAsync(
                registry,
                provider.ModuleName,
                provider.GetTools(_serviceProvider),
                cancellationToken);
        }

        var explicitlyOwnedModules = providers
            .Select(provider => provider.ModuleName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var vectorStorageModules = _serviceProvider
            .GetServices<ModuleDescriptor>()
            .Where(module => module.Category == ModuleCategory.VectorStorage)
            .Where(module => !explicitlyOwnedModules.Contains(module.Name))
            .ToArray();

        if (vectorStorageModules.Length == 0)
        {
            return;
        }

        var ragManagement = _serviceProvider
            .GetRequiredService<IRagManagementService>();
        var catalog = _serviceProvider.GetService<IRagCatalogStore>();
        var configResolver = _serviceProvider
            .GetService<IRagSearchConfigResolver>();
        var runStore = _serviceProvider.GetService<IRunStore>();
        // RAG is a platform capability, not a tool owned by one concrete
        // vector-store module. The management service resolves the tenant's
        // active vector backend and enforces module enablement at execution.
        // Registering once also avoids duplicate tool names overwriting each
        // other in InMemoryToolRegistry, which could leave the descriptor
        // owned by a disabled module and hide it from DefaultAgent.
        await RegisterToolsAsync(
            registry,
            moduleName: null,
            [
                new RagRetrievalTool(
                    ragManagement,
                    catalog,
                    configResolver,
                    runStore,
                    _serviceProvider.GetService<IAgentKnowledgeBaseResolver>(),
                    _serviceProvider.GetService<IAgentRegistry>()),
                new RagDocumentSearchTool(
                    ragManagement,
                    catalog,
                    configResolver,
                    runStore,
                    _serviceProvider.GetService<IAgentKnowledgeBaseResolver>(),
                    _serviceProvider.GetService<IAgentRegistry>())
            ],
            cancellationToken);
    }

    private async Task RegisterToolsAsync(
        InMemoryToolRegistry registry,
        string? moduleName,
        IReadOnlyList<object> tools,
        CancellationToken cancellationToken)
    {
        foreach (var tool in tools)
        {
            var toolType = tool.GetType();
            _logger.LogDebug(
                "Registering tool {ToolType} for module {ModuleName}",
                toolType.Name,
                moduleName);

            await registry.RegisterAsync(
                toolType,
                instance: tool,
                moduleName,
                cancellationToken);
        }
    }
}
