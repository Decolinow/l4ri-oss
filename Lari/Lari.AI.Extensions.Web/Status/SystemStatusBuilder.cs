using System.Diagnostics;
using System.Reflection;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>The model-provider card of a tenant.</summary>
/// <param name="Registered">Model-provider modules registered in the host.</param>
/// <param name="Enabled">Of those, enabled for the tenant (core modules count as enabled).</param>
/// <param name="Configured">Enabled providers with every required, editable parameter filled.</param>
/// <param name="EnabledWithoutConfiguration">Enabled providers that miss a required parameter.</param>
/// <param name="DefaultAgentProvider">The provider module the default agent resolves to, or null when unresolved.</param>
/// <param name="DefaultAgentProviderName">Its display name.</param>
/// <param name="DefaultAgentModel">The model of the default agent, or null when none or blank.</param>
public sealed record SystemStatusProviders(
    int Registered, int Enabled, int Configured, int EnabledWithoutConfiguration,
    string? DefaultAgentProvider, string? DefaultAgentProviderName, string? DefaultAgentModel);

/// <summary>A vector or graph store card.</summary>
/// <param name="Active">The module name the runtime uses for the tenant, or null when none is active.</param>
/// <param name="Available">Names of every registered module of that category.</param>
public sealed record SystemStatusStore(string? Active, IReadOnlyList<string> Available);

/// <summary>The budget card of a tenant.</summary>
/// <param name="Active">Number of budgets in the tenant's progress report.</param>
/// <param name="Breached">How many of them are breached.</param>
public sealed record SystemStatusBudgets(int Active, int Breached);

/// <summary>The persistence backend of the host.</summary>
/// <param name="Backend">The backend id: <c>memory</c>, <c>mongodb</c>, <c>postgresql</c> or <c>custom</c>.</param>
/// <param name="DisplayName">Name to show.</param>
/// <param name="IsDurable">False for the in-memory backend, whose data is lost on restart.</param>
public sealed record SystemStatusPersistence(string Backend, string DisplayName, bool IsDurable);

/// <summary>The telemetry wiring of the host; only host names are given, never a full URL.</summary>
/// <param name="Enabled">Whether <c>Lari:Observability:Enabled</c> is on.</param>
/// <param name="OtlpConfigured">Whether an OTLP endpoint is configured.</param>
/// <param name="OtlpHost">Host name of the OTLP endpoint, or null.</param>
/// <param name="ScrapeEnabled">Whether the metrics scrape endpoint is enabled (<c>Lari:Observability:Metrics:Scrape:Enabled</c>).</param>
/// <param name="LokiConfigured">Whether Loki logging is on and has a URL.</param>
/// <param name="LokiHost">Host name of the Loki URL, or null.</param>
public sealed record SystemStatusTelemetry(
    bool Enabled, bool OtlpConfigured, string? OtlpHost, bool ScrapeEnabled, bool LokiConfigured, string? LokiHost);

/// <summary>The remote MCP wiring of the host.</summary>
/// <param name="AllowedHostCount">Number of hosts remote MCP servers may use.</param>
/// <param name="AllowedHosts">Those host names.</param>
/// <param name="OAuthEnabled">The operator switch of the OAuth sign-in of remote MCP servers (<c>oauthEnabled</c> in JSON).</param>
public sealed record SystemStatusMcp(
    int AllowedHostCount,
    IReadOnlyList<string> AllowedHosts,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauthEnabled")] bool OAuthEnabled = false);

/// <summary>The build and process of the host.</summary>
/// <param name="Version">The informational version of the entry assembly, falling back to its assembly version, then <c>unknown</c>.</param>
/// <param name="StartedAt">When the process started (UTC), or null when it cannot be read.</param>
public sealed record SystemStatusBuild(string Version, DateTimeOffset? StartedAt);

/// <summary>Install-wide fields. Returned only to a caller that holds <c>lari.platform.view</c>.</summary>
public sealed record SystemStatusHost(
    SystemStatusPersistence Persistence,
    bool EntityExtractionEnabled,
    SystemStatusTelemetry Telemetry,
    string StorageProvider,
    SystemStatusMcp Mcp,
    SystemStatusBuild Build)
{
    /// <summary>The background probes of the dependencies (state, latency, last healthy).</summary>
    public SystemStatusHealth? Health { get; init; }

    /// <summary>The thresholds the severities were computed from, so a card can print "amber above 500 ms".</summary>
    public StatusThresholds? Thresholds { get; init; }

    /// <summary>The retention settings in force (null when the contributor could not answer, see <c>unavailable</c>).</summary>
    public IReadOnlyList<SystemStatusRetentionRow>? Retention { get; init; }

    /// <summary>The run and rate limits in force.</summary>
    public SystemStatusLimits? Limits { get; init; }

    /// <summary>The entity extraction thresholds in force.</summary>
    public SystemStatusExtraction? Extraction { get; init; }

    /// <summary>The last backup this install can see.</summary>
    public SystemStatusBackup? Backup { get; init; }

    /// <summary>The access cache: mode, circuit, invalidation feed and in-process entries (mode <c>off</c> when the host runs without it).</summary>
    public Lari.AI.Runtime.Identity.Caching.AccessCacheStatus? AccessCache { get; init; }
}

/// <summary>A part of the answer that could not be collected (a contributor that timed out or failed) and why, in one line.</summary>
public sealed record SystemStatusUnavailable(string Key, string Reason);

/// <summary>The cards that depend on the tenant only: providers, stores, budgets and the attention items of those.</summary>
public sealed record SystemStatusTenantCards(
    SystemStatusProviders Providers,
    SystemStatusStore VectorStore,
    SystemStatusStore GraphStore,
    SystemStatusBudgets? Budgets,
    IReadOnlyList<StatusAttentionItem> Attention);

/// <summary>The answer of <c>GET /api/admin/system/status</c>.</summary>
/// <param name="GeneratedAt">When the answer was composed (UTC).</param>
/// <param name="Attention">The "needs attention" items, critical first.</param>
/// <param name="Providers">The model-provider card.</param>
/// <param name="VectorStore">The vector store card.</param>
/// <param name="GraphStore">The graph store card.</param>
/// <param name="Budgets">The budget card, or null when the budget service could not answer.</param>
/// <param name="Approvals">The approvals card, or null when its contributor did not answer.</param>
/// <param name="Host">The install-wide section; null for a caller without <c>lari.platform.view</c>.</param>
/// <param name="HostWithheld">True when <paramref name="Host"/> was left out because of the caller's permissions.</param>
/// <param name="Unavailable">The parts that could not be collected, with the reason.</param>
public sealed record SystemStatusReport(
    DateTimeOffset GeneratedAt,
    IReadOnlyList<StatusAttentionItem> Attention,
    SystemStatusProviders Providers,
    SystemStatusStore VectorStore,
    SystemStatusStore GraphStore,
    SystemStatusBudgets? Budgets,
    SystemStatusApprovals? Approvals,
    SystemStatusHost? Host,
    bool HostWithheld,
    IReadOnlyList<SystemStatusUnavailable> Unavailable)
{
    /// <summary>The last run of each scheduled trigger of the tenant; null when it could not be read.</summary>
    public IReadOnlyList<SystemStatusScheduledTrigger>? ScheduledTriggers { get; init; }
}

/// <summary>
/// Gathers the tenant cards and the host base of the status through the existing ports (module registry, enablement and configuration stores,
/// the default-agent provider resolver, the budget progress service) and the host configuration. It reads no store of its own (the
/// counts come from the contributors) and returns names and counts only: no key, connection string or URL with credentials (an endpoint is reduced to its host).
/// </summary>
public sealed class SystemStatusBuilder(
    IModuleRegistry modules,
    IModuleEnablementStore enablement,
    IConfiguration configuration,
    IModuleConfigStore? configStore = null,
    ISecretEncryptionService? encryption = null,
    IDefaultAgentProviderResolver? defaultProvider = null,
    IBudgetProgressService? budgetProgress = null,
    IActiveVectorStoreProvider? activeVectorStore = null,
    IActiveGraphStoreProvider? activeGraphStore = null,
    IServiceProvider? services = null,
    Func<DateTimeOffset?>? startedAt = null)
{
    private const string SystemModuleName = "_system";
    private const string ActiveVectorStoreParameterName = "active_vector_store";
    private const string RetrievalCapability = "retrieval";

    private static async Task<string?> SafeAsync(Func<ValueTask<string?>> resolve)
    {
        try
        {
            return await resolve();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the provider, vector store, graph store and budget cards of the tenant and their attention items. The default-agent resolver, budget service and OAuth-connection checks are optional and failures there are swallowed (the card is left empty), but a failing module registry or enablement store propagates.
    /// </summary>
    /// <param name="tenantId">The tenant to describe.</param>
    /// <param name="cancellationToken">Aborts the store reads.</param>
    /// <returns>The tenant cards.</returns>
    public async Task<SystemStatusTenantCards> BuildTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var registered = modules.ListRegistered();
        var records = (await enablement.ListAsync(tenantId, cancellationToken))
            .ToDictionary(record => record.ModuleName, StringComparer.OrdinalIgnoreCase);
        var attention = new List<StatusAttentionItem>();

        var providers = registered.Where(module => module.Category == ModuleCategory.ModelProvider).ToArray();
        var enabledProviders = 0;
        var configuredProviders = 0;
        var enabledWithoutConfiguration = 0;
        foreach (var provider in providers)
        {
            if (!IsEnabled(provider, records))
            {
                continue;
            }

            enabledProviders++;
            var missing = await MissingRequiredAsync(provider, tenantId, cancellationToken);
            if (missing.Length == 0)
            {
                configuredProviders++;
            }
            else
            {
                enabledWithoutConfiguration++;
                attention.Add(new StatusAttentionItem(
                    "warning", "provider-needs-configuration",
                    $"{provider.DisplayName} is enabled without {string.Join(", ", missing)}",
                    "Fill the missing parameter or turn the provider off.", $"modules?category={ModuleCategory.ModelProvider}"));
            }
        }

        if (enabledProviders == 0)
        {
            attention.Add(new StatusAttentionItem(
                "critical", "no-model-provider", "No model provider is enabled",
                "Agents cannot answer until a model provider is enabled and configured.", $"modules?category={ModuleCategory.ModelProvider}"));
        }

        foreach (var module in registered.Where(module => module.Category != ModuleCategory.ModelProvider && IsEnabled(module, records)))
        {
            var missing = await MissingRequiredAsync(module, tenantId, cancellationToken);
            if (missing.Length > 0)
            {
                attention.Add(new StatusAttentionItem(
                    "warning", "module-needs-configuration",
                    $"{module.DisplayName} needs configuration",
                    $"Missing: {string.Join(", ", missing)}.", "modules"));
            }
        }

        DefaultAgentProviderResolution? resolved = null;
        if (defaultProvider is not null)
        {
            try
            {
                resolved = await defaultProvider.ResolveAsync(tenantId, cancellationToken);
            }
            catch (Exception)
            {
                // A resolver that cannot answer leaves the card without a default provider.
            }
        }

        var providerCard = new SystemStatusProviders(
            providers.Length, enabledProviders, configuredProviders, enabledWithoutConfiguration,
            resolved?.Provider, resolved?.DisplayName, string.IsNullOrWhiteSpace(resolved?.Model) ? null : resolved!.Model);

        var vector = registered.Where(module => module.Category == ModuleCategory.VectorStorage).ToArray();
        // The module the runtime resolves (binding, stored choice, then the first enabled one), not only a stored choice:
        // a single enabled Qdrant with no stored selection is still the active vector store.
        string? activeVector = null;
        if (activeVectorStore is not null)
        {
            activeVector = await SafeAsync(() => activeVectorStore.GetActiveVectorStoreAsync(tenantId, RetrievalCapability, cancellationToken));
        }
        else
        {
            if (configStore is not null)
            {
                var stored = await configStore.GetAsync(tenantId, SystemModuleName, ActiveVectorStoreParameterName, cancellationToken);
                activeVector = string.IsNullOrWhiteSpace(stored?.Value) ? null : stored.Value;
            }

            activeVector ??= vector.FirstOrDefault(module => IsEnabled(module, records))?.Name;
        }

        var graph = registered.Where(module => module.Category == ModuleCategory.GraphStorage).ToArray();
        var activeGraph = activeGraphStore is not null
            ? await SafeAsync(() => activeGraphStore.GetActiveGraphStoreAsync(tenantId, RetrievalCapability, cancellationToken))
            : graph.FirstOrDefault(module => IsEnabled(module, records))?.Name;

        SystemStatusBudgets? budgets = null;
        if (budgetProgress is not null)
        {
            try
            {
                var report = await budgetProgress.GetReportAsync(tenantId, cancellationToken);
                budgets = new SystemStatusBudgets(report.Budgets.Count, report.Budgets.Count(budget => budget.IsBreached));
                if (budgets.Breached > 0)
                {
                    attention.Add(new StatusAttentionItem(
                        "warning", "budget-breached", $"{budgets.Breached} budget(s) breached",
                        "Runs in the scope of a breached budget are refused until the period ends or the limit is raised.", null));
                }

                // A money budget only counts usage in the currency of the pricing catalog, so one in another currency never fills or blocks.
                var uncounted = report.Budgets.Count(budget =>
                    budget.LimitType == BudgetLimitType.Currency && !BudgetCurrencyPolicy.IsSupported(budget.Currency));
                if (uncounted > 0)
                {
                    attention.Add(new StatusAttentionItem(
                        "warning", "budget-currency-unsupported", $"{uncounted} budget(s) in a currency that counts no usage",
                        $"Money budgets count only usage in {BudgetCurrencyPolicy.CatalogCurrency}, the currency of the pricing catalog. A budget in another currency never accumulates and never blocks a run; replace it with one in {BudgetCurrencyPolicy.CatalogCurrency}.", null));
                }
            }
            catch (Exception)
            {
                // Budgets stay out of the report when the service cannot answer.
            }
        }

        AddPriceCatalogAttention(attention);
        await AddUnpricedCallsAttentionAsync(tenantId, attention, cancellationToken);
        await AddMcpOAuthAttentionAsync(tenantId, attention, cancellationToken);

        return new SystemStatusTenantCards(
            providerCard,
            new SystemStatusStore(activeVector, vector.Select(module => module.Name).ToArray()),
            new SystemStatusStore(activeGraph, graph.Select(module => module.Name).ToArray()),
            budgets,
            attention.ToArray());
    }

    private void AddPriceCatalogAttention(List<StatusAttentionItem> attention)
    {
        if (services?.GetService(typeof(IPricingCatalog)) is not IPricingCatalog catalog)
        {
            return;
        }

        var staleAfterDays = (services.GetService(typeof(BillingOptions)) as BillingOptions)?.CatalogStaleAfterDays
            ?? BillingOptions.DefaultCatalogStaleAfterDays;
        var status = catalog.GetStatus(DateOnly.FromDateTime(DateTime.UtcNow), staleAfterDays);
        if (status.IsStale)
        {
            attention.Add(new StatusAttentionItem(
                "warning", "pricing-catalog-stale", $"The price catalog is {status.OldestAgeDays} days old",
                "Costs and money budgets use list prices that may be outdated. Update the package, point Lari:Billing:CatalogPath at newer price files or set the prices by hand.", null));
        }
    }

    // A call without a stored cost counts as zero in costs and money budgets, so the totals are lower than what was spent.
    private async Task AddUnpricedCallsAttentionAsync(string tenantId, List<StatusAttentionItem> attention, CancellationToken cancellationToken)
    {
        const int WindowDays = 30;
        try
        {
            if (services?.GetService(typeof(IUsageAnalyticsService)) is not IUsageAnalyticsService analytics)
            {
                return;
            }

            var until = DateTimeOffset.UtcNow;
            var report = await analytics.GetReportAsync(tenantId, until.AddDays(-WindowDays), until, cancellationToken);
            var unpriced = report.ByExecution.Where(row => row.UnpricedRecords > 0).ToArray();
            var calls = unpriced.Sum(row => row.UnpricedRecords) + report.Supporting.UnpricedCalls;
            if (calls == 0)
            {
                return;
            }

            var models = string.Join(", ", unpriced
                .Select(row => string.Join('/', new[] { row.Provider, row.Model }.Where(part => !string.IsNullOrWhiteSpace(part))))
                .Where(model => model.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Take(3));
            attention.Add(new StatusAttentionItem(
                "warning", "unpriced-model-calls",
                $"{calls} {(calls == 1 ? "call has" : "calls have")} no known cost, so the real total is a little higher.",
                $"In the last {WindowDays} days they count as zero in costs and money budgets."
                + (models.Length > 0 ? $" Models: {models}." : string.Empty), "pricing"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The item stays out of the report when the usage cannot be read.
        }
    }

    // An OAuth-connected MCP server that needs an administrator to authorize it again is a warning (its tool calls fail until then).
    private async Task AddMcpOAuthAttentionAsync(string tenantId, List<StatusAttentionItem> attention, CancellationToken cancellationToken)
    {
        try
        {
            if (services?.GetService(typeof(Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore)) is not Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore store
                || services.GetService(typeof(Lari.AI.Core.Integrations.Ports.IIntegrationCatalogStore)) is not Lari.AI.Core.Integrations.Ports.IIntegrationCatalogStore catalog
                || !McpRemoteOptions.Read(configuration).OAuth.Enabled)
            {
                return;
            }

            var waiting = (await store.ListConnectionsAsync(tenantId, cancellationToken))
                // A user's own connection is for that user to fix, not an administrator.
                .Where(connection => connection.Status == Lari.AI.Core.Integrations.OAuth.McpOAuthConnectionStatus.NeedsAuthorization
                    && connection.Subject == tenantId)
                .Select(connection => connection.ServerId)
                .ToHashSet();
            if (waiting.Count == 0)
            {
                return;
            }

            var names = (await catalog.ListMcpServersAsync(tenantId, cancellationToken))
                .Where(server => waiting.Contains(server.Id) && server.OAuth is not null)
                .Select(server => server.Name)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (names.Length > 0)
            {
                attention.Add(new StatusAttentionItem(
                    "warning", "mcp-oauth-needs-authorization",
                    $"{names.Length} MCP server(s) need to be authorized again",
                    $"Their tool calls fail until an administrator reconnects them: {string.Join(", ", names)}.", "integrations"));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The status never fails because of a store that cannot answer.
        }
    }

    /// <summary>The install-wide base of the host section and its attention items (the data of the contributors is added by the service).</summary>
    public (SystemStatusHost Host, IReadOnlyList<StatusAttentionItem> Attention) BuildHostBase()
    {
        var host = BuildHost();
        var attention = new List<StatusAttentionItem>();
        if (!host.Persistence.IsDurable)
        {
            attention.Add(new StatusAttentionItem(
                "critical", "persistence-in-memory", "Persistence is in memory",
                "Users, agents and settings are lost when the host restarts. Configure MongoDB or PostgreSQL.", null));
        }

        return (host, attention);
    }

    private SystemStatusHost BuildHost()
    {
        Type? storeType = null;
        try
        {
            storeType = HostPersistence.StoreTypeOf(services?.GetService(typeof(IUserAccessStore)));
        }
        catch (Exception)
        {
            // A store that cannot be built right now is reported as custom.
        }

        var info = HostPersistence.Describe(storeType);
        var otlp = FirstHost("Lari:Observability:Otlp:Endpoint", "OpenTelemetry:Exporter:Otlp:Endpoint");
        var loki = configuration.GetValue("Logging:Loki:Enabled", true) ? FirstHost("Logging:Loki:Url") : null;
        var mcpOptions = McpRemoteOptions.Read(configuration);
        var mcpHosts = mcpOptions.AllowedHosts;
        var storage = configuration["Modules:storage:DefaultProvider"];
        var entry = Assembly.GetEntryAssembly();
        var version = entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? entry?.GetName().Version?.ToString()
            ?? typeof(SystemStatusBuilder).Assembly.GetName().Version?.ToString()
            ?? "unknown";

        return new SystemStatusHost(
            new SystemStatusPersistence(info.Backend, info.DisplayName, info.IsDurable),
            configuration.GetValue("Rag:EntityExtraction:Enabled", false),
            new SystemStatusTelemetry(
                configuration.GetValue("Lari:Observability:Enabled", false),
                otlp is not null, otlp,
                configuration.GetValue("Lari:Observability:Metrics:Scrape:Enabled", false),
                loki is not null, loki),
            string.IsNullOrWhiteSpace(storage) ? "storage-local" : storage,
            new SystemStatusMcp(mcpHosts.Count, mcpHosts, mcpOptions.OAuth.Enabled),
            new SystemStatusBuild(version, startedAt is null ? ProcessStart() : startedAt()))
        {
            AccessCache = (services?.GetService(typeof(Lari.AI.Runtime.Identity.Caching.AccessCacheCoordinator)) as Lari.AI.Runtime.Identity.Caching.AccessCacheCoordinator)?.Status
                ?? new Lari.AI.Runtime.Identity.Caching.AccessCacheStatus("off", "closed", "none", 0, false, null)
        };
    }

    private static DateTimeOffset? ProcessStart()
    {
        try
        {
            return new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The host name of the first configured URL, never its user info, path or query.</summary>
    private string? FirstHost(params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            {
                return uri.Host;
            }
        }

        return null;
    }

    private static bool IsEnabled(ModuleDescriptor module, Dictionary<string, ModuleEnablementRecord> records)
        => module.IsCore || (records.TryGetValue(module.Name, out var record) && record.IsEnabled);

    private async Task<string[]> MissingRequiredAsync(ModuleDescriptor module, string tenantId, CancellationToken cancellationToken)
    {
        if (module.IsCore || !module.Parameters.Any(parameter => parameter.IsRequired && !parameter.IsReadOnly))
        {
            return [];
        }

        var resolved = await ModuleParameterResolver.ResolveAsync(
            module, tenantId, module.Name, configStore, configuration, encryption, cancellationToken);
        return module.Parameters
            .Where(parameter => parameter.IsRequired
                && !parameter.IsReadOnly
                && (!resolved.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)))
            .Select(parameter => parameter.Name)
            .ToArray();
    }
}
