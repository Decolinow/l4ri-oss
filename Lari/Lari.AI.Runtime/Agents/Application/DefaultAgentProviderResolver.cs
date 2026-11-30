using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Ordered provider preference of the automatic DefaultAgent (<c>DefaultAgent:ProviderPreference</c>). The first module of
/// the list that is enabled for the tenant and fully configured serves the run.
/// </summary>
public sealed record DefaultAgentProviderOptions
{
    /// <summary>The module names tried, in order, when the host does not set <c>DefaultAgent:ProviderPreference</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultPreference =
    [
        "anthropic", "google-gemini", "openrouter", "amazon", "google", "openai", "zai", "pollinations", "local-echo"
    ];

    /// <summary>The module names tried in order; defaults to <see cref="DefaultPreference"/>.</summary>
    public IReadOnlyList<string> ProviderPreference { get; init; } = DefaultPreference;

    /// <summary>
    /// Reads <c>DefaultAgent:ProviderPreference</c>: a comma-separated value (<c>DefaultAgent__ProviderPreference=a,b</c>) or an
    /// indexed list (<c>DefaultAgent:ProviderPreference:0</c>). Empty or missing keeps <see cref="DefaultPreference"/>.
    /// </summary>
    public static DefaultAgentProviderOptions FromConfiguration(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("DefaultAgent:ProviderPreference");
        if (section is null)
        {
            return new DefaultAgentProviderOptions();
        }

        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            names.AddRange(section.Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        names.AddRange(section.GetChildren()
            .Select(child => child.Value?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))!);

        var distinct = names
            .Select(name => name.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return distinct.Length == 0
            ? new DefaultAgentProviderOptions()
            : new DefaultAgentProviderOptions { ProviderPreference = distinct };
    }
}

/// <summary>What the resolver found out about one module of the preference list.</summary>
/// <param name="Module">Canonical module name.</param>
/// <param name="Usable">True for the module that was chosen, or that would have been usable.</param>
/// <param name="Reason">Why a module was skipped (<c>not registered</c>, <c>not enabled</c>, <c>not configured: ApiKey</c>), or <c>usable</c>.</param>
public sealed record DefaultAgentProviderCandidate(string Module, bool Usable, string Reason);

/// <summary>The provider and model the automatic DefaultAgent uses for a tenant.</summary>
/// <param name="Provider">Canonical module name, the chat client name of the run.</param>
/// <param name="DisplayName">Human name of the module (<c>OpenRouter</c>).</param>
/// <param name="Model">The module's default model; empty when the module declares none (the provider then picks).</param>
/// <param name="Considered">Every module tried, in order, up to the chosen one, with the reason each earlier one was skipped.</param>
public sealed record DefaultAgentProviderResolution(
    string Provider,
    string DisplayName,
    string Model,
    IReadOnlyList<DefaultAgentProviderCandidate> Considered);

/// <summary>Resolves the provider and model of the DefaultAgent when the host does not pin them.</summary>
public interface IDefaultAgentProviderResolver
{
    /// <summary>The first usable provider of the preference list for the tenant, or <c>null</c> when none is usable.</summary>
    ValueTask<DefaultAgentProviderResolution?> ResolveAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Every module of the preference list with its state for the tenant (diagnostics and the admin catalog).</summary>
    ValueTask<IReadOnlyList<DefaultAgentProviderCandidate>> ExplainAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IDefaultAgentProviderResolver"/>. A module is usable when it is registered as a model provider with a
/// chat client factory, enabled for the tenant, and has a value for every required parameter (host configuration, then the
/// tenant's stored value, then the declared default). A module with no required parameter but credentials that are
/// nevertheless needed (AWS Bedrock) must have one of its credential sets configured.
/// </summary>
public sealed class DefaultAgentProviderResolver : IDefaultAgentProviderResolver
{
    // Modules with no required parameter that still need credentials: one group (all of its names) must resolve.
    private static readonly IReadOnlyDictionary<string, string[][]> CredentialGroups =
        new Dictionary<string, string[][]>(StringComparer.OrdinalIgnoreCase)
        {
            ["amazon"] = [["ApiKey"], ["AccessKey", "SecretKey"], ["ProfileName"]]
        };

    private static readonly string[] ModelParameterNames = ["Model", "ModelId", "DefaultModel"];

    private readonly IModuleRegistry _modules;
    private readonly IModuleEnablementStore _enablement;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryption;
    private readonly IConfiguration? _configuration;
    private readonly IReadOnlyCollection<string> _factoryModules;
    private readonly IReadOnlyList<string> _preference;

    /// <summary>
    /// Creates the resolver from the module registry, the enablement store and the chat client factories.
    /// </summary>
    public DefaultAgentProviderResolver(
        IModuleRegistry modules,
        IModuleEnablementStore enablement,
        IEnumerable<IChatClientFactory> factories,
        DefaultAgentProviderOptions? options = null,
        IModuleConfigStore? configStore = null,
        ISecretEncryptionService? encryption = null,
        IConfiguration? configuration = null,
        IEnumerable<string>? additionalChatClientModules = null,
        ILogger? logger = null)
    {
        _modules = modules;
        _enablement = enablement;
        _configStore = configStore;
        _encryption = encryption;
        _configuration = configuration;
        _preference = (options ?? new DefaultAgentProviderOptions()).ProviderPreference;
        _factoryModules = factories.Select(factory => factory.ModuleName)
            .Concat(additionalChatClientModules ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Once per process: the order decides which provider every automatic run and supporting call uses. Module names only.
        logger?.LogInformation(
            "DefaultAgent provider order (first enabled and configured module wins): {ProviderOrder}",
            string.Join(", ", _preference));
    }

    /// <inheritdoc />
    public async ValueTask<DefaultAgentProviderResolution?> ResolveAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        var considered = new List<DefaultAgentProviderCandidate>();
        foreach (var name in _preference)
        {
            var candidate = await EvaluateAsync(tenantId, name, cancellationToken);
            considered.Add(candidate.Candidate);
            if (candidate.Candidate.Usable)
            {
                return new DefaultAgentProviderResolution(
                    candidate.Candidate.Module,
                    candidate.Descriptor!.DisplayName,
                    candidate.Model,
                    considered);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DefaultAgentProviderCandidate>> ExplainAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        var result = new List<DefaultAgentProviderCandidate>();
        foreach (var name in _preference)
        {
            result.Add((await EvaluateAsync(tenantId, name, cancellationToken)).Candidate);
        }

        return result;
    }

    private async ValueTask<(DefaultAgentProviderCandidate Candidate, ModuleDescriptor? Descriptor, string Model)> EvaluateAsync(
        string tenantId, string name, CancellationToken cancellationToken)
    {
        var descriptor = _modules.ListRegistered().FirstOrDefault(module =>
            module.Category == ModuleCategory.ModelProvider
            && module.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null || !_factoryModules.Contains(descriptor.Name))
        {
            return (new DefaultAgentProviderCandidate(name, false, "not registered"), null, string.Empty);
        }

        var moduleName = descriptor.Name.ToLowerInvariant();
        var enablement = await _enablement.GetAsync(tenantId, moduleName, cancellationToken);
        if (!enablement.IsEnabled)
        {
            return (new DefaultAgentProviderCandidate(moduleName, false, "not enabled"), descriptor, string.Empty);
        }

        IReadOnlyDictionary<string, string> config;
        try
        {
            config = await ModuleParameterResolver.ResolveAsync(
                descriptor, tenantId, moduleName, _configStore, _configuration, _encryption, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A stored credential that cannot be decrypted (rotated key) is not usable; nothing of it is reported.
            return (new DefaultAgentProviderCandidate(moduleName, false, "not configured: credentials cannot be read"), descriptor, string.Empty);
        }

        var missing = descriptor.Parameters
            .Where(parameter => parameter.IsRequired
                && !(config.TryGetValue(parameter.Name, out var value) && !string.IsNullOrWhiteSpace(value)))
            .Select(parameter => parameter.Name)
            .ToArray();
        if (missing.Length > 0)
        {
            return (new DefaultAgentProviderCandidate(moduleName, false, $"not configured: {string.Join(", ", missing)}"), descriptor, string.Empty);
        }

        if (CredentialGroups.TryGetValue(moduleName, out var groups)
            && !groups.Any(group => group.All(parameter =>
                config.TryGetValue(parameter, out var value) && !string.IsNullOrWhiteSpace(value))))
        {
            var needed = string.Join(" or ", groups.Select(group => string.Join(" + ", group)));
            return (new DefaultAgentProviderCandidate(moduleName, false, $"not configured: {needed}"), descriptor, string.Empty);
        }

        return (new DefaultAgentProviderCandidate(moduleName, true, "usable"), descriptor, DefaultModelOf(moduleName, config));
    }

    /// <summary>The model of the module's own configuration (host, tenant, then declared default), never an agent's.</summary>
    private static string DefaultModelOf(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        foreach (var parameter in ModelParameterNames)
        {
            if (config.TryGetValue(parameter, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        // OpenRouter declares no default of its own; this is the model the provider catalog offers first.
        return moduleName.Equals("openrouter", StringComparison.OrdinalIgnoreCase) ? "google/gemini-3.5-flash-lite" : string.Empty;
    }
}
