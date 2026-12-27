using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;

namespace Lari.AI.Runtime.Placeholders.Application;

/// <summary>
/// Provides the built-in default agent's computed routing catalog. These
/// values are intentionally outside the tenant-editable placeholder registry.
/// </summary>
public sealed class DefaultAgentRoutingPlaceholderProvider(
    IAgentRegistry registry,
    IAgentTopologyResolver topology,
    AgentRoutingContextOptions? options = null,
    IRagCatalogStore? catalog = null,
    IToolRegistry? tools = null,
    IToolExposurePolicy? toolExposurePolicy = null,
    ISystemSettingsStore? settingsStore = null,
    IAgentWorkspaceDirectory? workspaceDirectory = null,
    IAgentKnowledgeBaseResolver? knowledgeBases = null) : IRuntimePlaceholderProvider
{
    private readonly IAgentKnowledgeBaseResolver _knowledgeBases =
        knowledgeBases ?? new DefaultAgentKnowledgeBaseResolver(catalog);
    private const string CachePrefix = "__defaultAgent.routing.";
    private readonly DefaultAgentRoutingContextFormatter _formatter =
        new(options ?? new AgentRoutingContextOptions());

    /// <summary>The placeholders the provider resolves.</summary>
    public IReadOnlyList<PlaceholderDescriptor> Descriptors { get; } =
    [
        new() { Name = "defaultAgent.routingContext", Description = "Complete first-level agent routing catalog for the current organization and user.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.firstLevelAgents", Description = "Compact list of first-level agents available to the default agent.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.knowledgeBases", Description = "Agent-to-knowledge-base availability for the current context.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.catalogVersion", Description = "Short catalog version used to diagnose routing context changes.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.ragCollections", Description = "Knowledge collections configured on the default agent.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.workspaceContext", Description = "Bounded inventory and usage guidance for the current session workspace.", OwnerModule = "Default agent" },
        new() { Name = "defaultAgent.contextGuidance", Description = "Retrieval guidance derived from the tools available to the current user.", OwnerModule = "Default agent" }
    ];

    /// <summary>Whether the name is one of the placeholders of the provider.</summary>
    public bool CanResolve(string name) =>
        name.Equals("defaultAgent.routingContext", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.firstLevelAgents", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.knowledgeBases", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.catalogVersion", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.ragCollections", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.workspaceContext", StringComparison.OrdinalIgnoreCase)
        || name.Equals("defaultAgent.contextGuidance", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the value of the placeholder, or <c>null</c> when it has none.</summary>
    public async ValueTask<string?> ResolveAsync(
        string name,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (!CanResolve(name))
        {
            return null;
        }

        var agent = await registry.GetAsync(context.AgentId, context.TenantId, null, cancellationToken);
        if (agent?.Kind != AgentKind.BuiltInDefaultOrchestrator)
        {
            return null;
        }

        var persistedSettings = settingsStore is null
            ? null
            : await settingsStore.GetAsync(context.TenantId, cancellationToken);
        var contextSettings = persistedSettings?.DefaultAgentContext
            ?? new DefaultAgentContextSettings();
        if (!contextSettings.Enabled)
        {
            return string.Empty;
        }

        if ((name.Equals("defaultAgent.routingContext", StringComparison.OrdinalIgnoreCase)
                || name.Equals("defaultAgent.firstLevelAgents", StringComparison.OrdinalIgnoreCase)
                || name.Equals("defaultAgent.knowledgeBases", StringComparison.OrdinalIgnoreCase))
            && !contextSettings.IncludeRoutingCatalog)
        {
            return string.Empty;
        }

        if (name.Equals("defaultAgent.ragCollections", StringComparison.OrdinalIgnoreCase)
            && !contextSettings.IncludeRagCollections)
        {
            return string.Empty;
        }

        if (name.Equals("defaultAgent.workspaceContext", StringComparison.OrdinalIgnoreCase)
            && !contextSettings.IncludeWorkspaceInventory)
        {
            return string.Empty;
        }

        if (name.Equals("defaultAgent.contextGuidance", StringComparison.OrdinalIgnoreCase)
            && !contextSettings.IncludeRetrievalGuidance)
        {
            return string.Empty;
        }

        var key = CachePrefix + name;
        if (context.Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var snapshot = await topology.ResolveAsync(
            context.TenantId,
            context.UserId,
            context.AgentId,
            cancellationToken);
        snapshot = await WithinScopeAsync(snapshot, context, cancellationToken);
        context.Cache[CachePrefix + "defaultAgent.routingContext"] =
            _formatter.FormatRoutingContext(snapshot);
        context.Cache[CachePrefix + "defaultAgent.firstLevelAgents"] =
            _formatter.FormatFirstLevelAgents(snapshot);
        context.Cache[CachePrefix + "defaultAgent.knowledgeBases"] =
            _formatter.FormatKnowledgeBases(snapshot);
        context.Cache[CachePrefix + "defaultAgent.catalogVersion"] =
            _formatter.FormatCatalogVersion(snapshot);
        context.Cache[CachePrefix + "defaultAgent.ragCollections"] =
            await ResolveRagCollectionsAsync(agent, context, cancellationToken);
        context.Cache[CachePrefix + "defaultAgent.workspaceContext"] =
            ResolveWorkspaceContext(context);
        context.Cache[CachePrefix + "defaultAgent.contextGuidance"] =
            await ResolveContextGuidanceAsync(context, cancellationToken);

        return context.Cache.TryGetValue(key, out var resolved) ? resolved : null;
    }

    private async ValueTask<string> ResolveRagCollectionsAsync(
        AgentDefinition agent,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        if (catalog is null || !await CanUseToolAsync(
                "search_knowledge_base",
                context,
                cancellationToken))
        {
            return "- none available to this user";
        }

        var collections = await catalog.ListCollectionsAsync(
            context.TenantId,
            cancellationToken);
        var configured = await _knowledgeBases.ResolveSummariesAsync(agent, context.TenantId, cancellationToken);
        return _formatter.FormatRagCollections(
            collections.Where(collection => KnowledgeScope.IsVisible(collection.ScopeLabel, context.KnowledgeScope)
                && configured.Contains(new KnowledgeBaseSummary(collection.Name, collection.Description))).ToList());
    }

    // Drops the agents and knowledge bases of another scope than the one the run is pinned to.
    private async ValueTask<AgentTopologySnapshot> WithinScopeAsync(
        AgentTopologySnapshot snapshot,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.KnowledgeScope))
        {
            return snapshot;
        }

        var hiddenAgents = (await registry.ListAsync(context.TenantId, cancellationToken))
            .Where(candidate => !KnowledgeScope.IsVisible(candidate, context.KnowledgeScope))
            .Select(candidate => candidate.Id)
            .ToHashSet();
        var hiddenBases = catalog is null
            ? []
            : (await catalog.ListCollectionsAsync(context.TenantId, cancellationToken))
                .Where(collection => !KnowledgeScope.IsVisible(collection.ScopeLabel, context.KnowledgeScope))
                .Select(collection => collection.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var agents = snapshot.FirstLevelAgents
            .Where(summary => !hiddenAgents.Contains(summary.Id))
            .Select(summary =>
            {
                var bases = summary.KnowledgeBases.Where(knowledge => !hiddenBases.Contains(knowledge.Name)).ToList();
                return summary with
                {
                    KnowledgeBases = bases,
                    TotalKnowledgeBases = summary.TotalKnowledgeBases - (summary.KnowledgeBases.Count - bases.Count)
                };
            })
            .ToList();
        return snapshot with
        {
            FirstLevelAgents = agents,
            TotalFirstLevelAgents = snapshot.TotalFirstLevelAgents - (snapshot.FirstLevelAgents.Count - agents.Count)
        };
    }

    private string ResolveWorkspaceContext(PlaceholderResolutionContext context)
    {
        if (workspaceDirectory is null)
        {
            return "- workspace inventory unavailable";
        }

        try
        {
            var sessionDirectory = workspaceDirectory.GetSessionDirectory(
                context.TenantId,
                context.UserId,
                context.SessionId);
            var fileCount = Directory.EnumerateFiles(
                    sessionDirectory,
                    "*",
                    SearchOption.AllDirectories)
                .Count();
            var folderCount = Directory.EnumerateDirectories(
                    sessionDirectory,
                    "*",
                    SearchOption.AllDirectories)
                .Count();
            return $"files: {fileCount}; folders: {folderCount}; scope: current session workspace. "
                + "Use the workspace only when the request refers to uploaded files or when "
                + "the configured knowledge sources do not contain the needed evidence.";
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or DirectoryNotFoundException)
        {
            return "- workspace inventory unavailable";
        }
    }

    private async ValueTask<string> ResolveContextGuidanceAsync(
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        var guidance = new List<string>();
        if (await CanUseToolAsync("search_knowledge_base", context, cancellationToken))
        {
            guidance.Add("For documentary facts, search the matching shared knowledge collection first.");
        }

        if (await CanUseToolAsync("search_memory", context, cancellationToken))
        {
            guidance.Add("Use personal memory only for relevant preferences, prior decisions, or durable user context; do not treat it as documentary evidence.");
        }

        if (await CanUseToolAsync("find_in_file", context, cancellationToken))
        {
            guidance.Add("Inspect workspace files only as a last resort or when the user explicitly refers to an upload; search before reading a large file and read only the relevant ranges.");
        }

        return guidance.Count == 0
            ? "- no additional retrieval capability is available to this user"
            : string.Join("\n- ", guidance.Prepend(string.Empty)).TrimStart();
    }

    private async ValueTask<bool> CanUseToolAsync(
        string toolName,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        // Lightweight/unit-test hosts may not register the tool pipeline. In
        // that case the provider preserves its existing catalog behavior;
        // production hosts always wire both services.
        if (tools is null || toolExposurePolicy is null)
        {
            return true;
        }

        var descriptor = await tools.GetDescriptorAsync(
            toolName,
            context.TenantId,
            cancellationToken);
        if (descriptor is null)
        {
            return false;
        }

        var invocationContext = new ToolInvocationContext(
            "context-capability-check",
            toolName,
            "{}",
            context.RunId,
            context.TenantId)
        {
            UserId = context.UserId,
            SessionId = context.SessionId
        };
        return await toolExposurePolicy.CanExecuteToolAsync(
            descriptor,
            invocationContext,
            cancellationToken);
    }
}
