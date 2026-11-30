using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Hosting;

/// <summary>
/// Seeds the module enablement of the bootstrap tenant for a fresh install, so the core features can be shown without
/// switching each module on by hand. It is opt-in (<c>Lari:Modules:SeedDefaults=true</c>; the Compose file and the Helm
/// chart set it) so a host started without it keeps the explicit-enablement behavior.
/// <para>
/// Per registered module, in this order: an existing enablement record is an administrator decision and is never touched;
/// <c>Modules:{id}:Enabled</c> (<c>true</c> or <c>false</c>) decides next; otherwise the module is enabled when it is in the
/// default set. The default set is <c>Lari:Modules:DefaultEnabled</c> (comma-separated ids) or, when that is empty, the built-in
/// <see cref="BuiltInDefaultEnabled"/>. A module that needs credentials is enabled all the same: without a key a call to it fails
/// at call time and nothing else is affected. Only modules this host registers are considered, so a name that is not wired is ignored.
/// </para>
/// </summary>
public static class DefaultModuleSeeding
{
    private const string QdrantModuleName = "qdrant";

    /// <summary>Modules enabled for the bootstrap tenant by default: keyless core modules and the provider modules that only need a key.</summary>
    internal static readonly IReadOnlyList<string> BuiltInDefaultEnabled =
    [
        "usage-analytics", "documents", "in-memory-eventbus", "prompts", "skills", "storage-local",
        "openrouter", "anthropic", "google-gemini", "local-echo", "redis"
    ];

    internal static bool IsEnabled(IConfiguration configuration)
        => configuration.GetValue("Lari:Modules:SeedDefaults", false);

    /// <summary>
    /// Writes a disabled record for every module the operator turned off with <c>Modules:{id}:Enabled=false</c>, whether or not the
    /// defaults are seeded. Run it before the generic bootstrap, which would otherwise enable a module whose required parameters the
    /// host configured.
    /// </summary>
    public static async Task ApplyExplicitDisablesAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        string tenantId = "default",
        CancellationToken cancellationToken = default)
    {
        // No SeedDefaults check: an operator's explicit Modules:{id}:Enabled=false holds also when the defaults are not seeded,
        // where the generic bootstrap (a module whose required parameters the host supplies, such as Neo4j) would enable it.
        var enablementStore = services.GetRequiredService<IModuleEnablementStore>();
        var existing = await ListExistingAsync(enablementStore, tenantId, cancellationToken);
        foreach (var module in services.GetRequiredService<IModuleRegistry>().ListRegistered())
        {
            if (!existing.Contains(module.Name) && ExplicitSetting(configuration, module.Name) == false)
            {
                await enablementStore.UpsertAsync(
                    new ModuleEnablementRecord(tenantId, module.Name, false, DateTimeOffset.UtcNow, "system"),
                    cancellationToken);
            }
        }
    }

    /// <summary>Enables the default set (and every explicit <c>Enabled=true</c>) for the tenant, running the activation handlers.</summary>
    public static async Task SeedDefaultModulesAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        string tenantId = "default",
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled(configuration))
        {
            return;
        }

        var registry = services.GetRequiredService<IModuleRegistry>();
        var enablementStore = services.GetRequiredService<IModuleEnablementStore>();
        var activation = services.GetRequiredService<IModuleActivationService>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Api.DefaultModules");

        var registered = registry.ListRegistered();
        var defaults = ResolveDefaultSet(configuration);
        // Without Qdrant the in-memory vector store is the only vector backend, so it is part of the built-in default set. An
        // operator who lists the default set explicitly (Lari:Modules:DefaultEnabled) decides on it too, and can name it or leave it out.
        if (string.IsNullOrWhiteSpace(configuration["Lari:Modules:DefaultEnabled"])
            && !registered.Any(module => module.Name.Equals(QdrantModuleName, StringComparison.OrdinalIgnoreCase)))
        {
            defaults.Add("in-memory-vector");
        }

        var existing = await ListExistingAsync(enablementStore, tenantId, cancellationToken);
        foreach (var module in registered)
        {
            if (existing.Contains(module.Name))
            {
                continue;
            }

            var explicitSetting = ExplicitSetting(configuration, module.Name);
            var enable = explicitSetting ?? defaults.Contains(module.Name);
            if (!enable)
            {
                continue;
            }

            await activation.SetEnabledAsync(tenantId, module.Name, isEnabled: true, "system", cancellationToken);
            logger?.LogInformation("Enabled default module {ModuleName} for bootstrap tenant {TenantId}", module.Name, tenantId);
        }
    }

    internal static HashSet<string> ResolveDefaultSet(IConfiguration configuration)
    {
        var configured = configuration["Lari:Modules:DefaultEnabled"];
        var names = string.IsNullOrWhiteSpace(configured)
            ? BuiltInDefaultEnabled
            : configured.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
    }

    private static bool? ExplicitSetting(IConfiguration configuration, string moduleName)
    {
        var value = configuration[$"Modules:{moduleName}:Enabled"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return bool.TryParse(value.Trim(), out var parsed)
            ? parsed
            : throw new ArgumentException($"Modules:{moduleName}:Enabled must be true or false.");
    }

    private static async Task<HashSet<string>> ListExistingAsync(
        IModuleEnablementStore store, string tenantId, CancellationToken cancellationToken)
        => (await store.ListAsync(tenantId, cancellationToken))
            .Select(record => record.ModuleName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
