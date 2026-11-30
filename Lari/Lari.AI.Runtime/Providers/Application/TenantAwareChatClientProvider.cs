using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// A chat client provider that resolves the clients of a tenant through the factories of the modules enabled for it, using <c>inner</c> otherwise.
/// </summary>
public sealed class TenantAwareChatClientProvider : IChatClientProvider, IAsyncDisposable, IDisposable
{
    private readonly IChatClientProvider _inner;
    private readonly IModuleEnablementStore _enablementStore;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IConfiguration? _configuration;
    private readonly IReadOnlyDictionary<string, IChatClientFactory> _factoryMap;

    // Keyed by tenant, module and a fingerprint of the effective module configuration (host over tenant over default, with
    // the agent's applied values). Two agents whose settings come to the same configuration share a client however they
    // spelled their options, and a rotated key or a changed ceiling builds a new one. Bounded per tenant, least recently
    // used first; an evicted client is disposed.
    private readonly TenantChatClientCache _tenantClients = new(TenantChatClientCache.DefaultCapacityPerTenant);

    /// <summary>Creates the provider.</summary>
    public TenantAwareChatClientProvider(
        IChatClientProvider inner,
        IModuleEnablementStore enablementStore,
        IEnumerable<IChatClientFactory> factories,
        IModuleConfigStore? configStore = null,
        ISecretEncryptionService? encryptionService = null,
        IModuleRegistry? moduleRegistry = null,
        IConfiguration? configuration = null)
    {
        _inner = inner;
        _enablementStore = enablementStore;
        _configStore = configStore;
        _encryptionService = encryptionService;
        _moduleRegistry = moduleRegistry;
        _configuration = configuration;
        _factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public IChatClient? GetClient(string? name = null)
        => _inner.GetClient(name);

    /// <summary>
    /// The names a caller can resolve with <see cref="GetClientAsync(string?, string?, CancellationToken)"/>: the clients the host
    /// registered by name and the module id of every chat client factory (a tenant-enabled module builds its client on demand, so it
    /// is not in the inner registry). A name listed here that a tenant has not enabled still resolves to the module-not-enabled error.
    /// </summary>
    public IReadOnlyList<string> GetRegisteredClientNames()
        => _inner.GetRegisteredClientNames()
            .Concat(_factoryMap.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <inheritdoc />
    public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
        => GetClientAsync(name, tenantId, agentOptions: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IChatClient?> GetClientAsync(
        string? name,
        string? tenantId,
        IReadOnlyDictionary<string, string>? agentOptions,
        CancellationToken cancellationToken = default)
        => (await ResolveClientAsync(name, tenantId, agentOptions, cancellationToken)).Client;

    /// <inheritdoc />
    public async ValueTask<ChatClientResolution> ResolveClientAsync(
        string? name,
        string? tenantId,
        IReadOnlyDictionary<string, string>? agentOptions,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(tenantId))
        {
            return new ChatClientResolution(_inner.GetClient(name));
        }

        var moduleName = name.ToLowerInvariant();

        var enablement = await _enablementStore.GetAsync(tenantId, moduleName, cancellationToken);
        if (!enablement.IsEnabled)
        {
            throw new ModuleNotEnabledException(moduleName);
        }

        var requested = agentOptions is { Count: > 0 }
            ? agentOptions.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value)
            : null;
        if (requested is { Count: 0 })
        {
            requested = null;
        }

        if (!_factoryMap.TryGetValue(moduleName, out var factory))
        {
            return new ChatClientResolution(GetExplicitInnerClient(name), null, Ignored(requested, "no client factory for the module"));
        }

        // P1:
        // resolves host config (env var/appsettings, always wins) > tenant
        // config (IModuleConfigStore) > declared default — not just the
        // tenant's stored values, so a host-pinned parameter builds a client
        // even for a tenant who never touched the admin config UI.
        var descriptor = _moduleRegistry?.ListRegistered()
            .FirstOrDefault(d => d.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor, tenantId, moduleName, _configStore, _configuration, _encryptionService, cancellationToken);
        if (config.Count == 0)
        {
            // Nothing is configured for the module, so the host-registered client serves; options have nothing to layer on.
            return new ChatClientResolution(
                GetExplicitInnerClient(name), null, Ignored(requested, "the module has no configuration to layer them on"));
        }

        // The agent's settings go over the resolved module configuration (host > tenant > default), so the factory still
        // applies its own endpoint and ceiling policies to the merged result. The evaluator drops a secret, an endpoint, a
        // host-pinned or an invalid value and clamps a ceiling parameter to the operator's value; none of that fails the run.
        IReadOnlyDictionary<string, string> applied = new Dictionary<string, string>();
        IReadOnlyList<AgentProviderOptionIssue> issues = [];
        if (requested is not null)
        {
            if (descriptor is null)
            {
                issues = Ignored(requested, "the provider module is not described");
            }
            else
            {
                // A ceiling is a limit an operator set: a host-pinned value or a tenant-stored one, never the declared default.
                var limits = await ModuleParameterResolver.ResolveOperatorLimitsAsync(
                    descriptor, tenantId, moduleName, _configStore, _configuration, config, cancellationToken);
                var evaluation = AgentProviderOptions.Evaluate(
                    descriptor,
                    requested,
                    parameter => ModuleParameterResolver.IsHostPinned(moduleName, parameter, _configuration),
                    limits,
                    AgentProviderCeilingBehavior.Clamp);
                applied = evaluation.Applied;
                issues = evaluation.Issues;
            }
        }

        IReadOnlyDictionary<string, string> effective = config;
        if (applied.Count > 0)
        {
            var merged = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in applied)
            {
                merged[key] = value;
            }

            effective = merged;
        }

        // The resolution (applied values, issues) is this call's own; only the built client is shared.
        var fingerprint = TenantChatClientCache.Fingerprint(effective);
        var client = _tenantClients.TryGet(tenantId, moduleName, fingerprint)
            ?? _tenantClients.GetOrAdd(tenantId, moduleName, fingerprint, ModuleConfigurationGuard.Create(descriptor, moduleName, effective, () => factory.CreateClient(moduleName, effective)));
        return new ChatClientResolution(client, applied, issues);
    }

    private static IReadOnlyList<AgentProviderOptionIssue> Ignored(IReadOnlyDictionary<string, string>? requested, string reason)
        => requested is null
            ? []
            : requested.Keys
                .Select(key => new AgentProviderOptionIssue(key, AgentProviderOptionIssueKind.NotOverridable, $"'{key}' was not applied: {reason}."))
                .ToArray();

    /// <summary>
    /// Resolves a named provider without falling back to the process default. A run that specifies
    /// its provider explicitly must not silently switch to a different model when the name is
    /// misspelled or the configured provider has been removed.
    /// </summary>
    private IChatClient? GetExplicitInnerClient(string name) =>
        _inner.GetRegisteredClientNames().Any(
            registered => registered.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? _inner.GetClient(name)
            : null;

    /// <summary>Disposes every client this provider built (host shutdown); evicted clients are disposed on their grace period.</summary>
    public ValueTask DisposeAsync() => _tenantClients.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => _tenantClients.Dispose();
}
