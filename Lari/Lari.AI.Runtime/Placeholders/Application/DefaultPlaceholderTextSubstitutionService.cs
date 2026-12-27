using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Tools.Pipeline;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Placeholders.Application;

/// <summary>
/// Substitutes <c>${{name}}</c> placeholders in arbitrary text. Reserved system names resolve directly
/// from the <see cref="PlaceholderResolutionContext"/>; <c>prompt:key</c>
/// names are loaded from <see cref="IPromptCatalog"/> and recursively expanded;
/// every other name is looked up in the registry and resolved through the
/// matching <see cref="IPlaceholderResolver"/>. Unresolved placeholders are
/// left untouched in the output text.
/// <para>
/// Expansion depends on <see cref="PlaceholderResolutionContext.Trust"/>. Operator templates expand every source.
/// Untrusted text (user input, tool output) expands only the reserved run-context names; secrets, module
/// configuration, prompts, configured and tool-backed placeholders are left literal, so text fetched by a tool
/// can never cause a secret to reach the model or a tool to run.
/// </para>
/// </summary>
public sealed partial class DefaultPlaceholderTextSubstitutionService : IPlaceholderTextSubstitutionService
{
    [GeneratedRegex(@"\$\{\{\s*([A-Za-z_][A-Za-z0-9_.-]*|prompt:[A-Za-z0-9][A-Za-z0-9_.-]*|secret:[A-Za-z0-9_.-]+|module:[A-Za-z0-9_.-]+\.[A-Za-z0-9_.-]+)\s*\}\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderPattern();

    private readonly IPlaceholderRegistry _registry;
    private readonly IReadOnlyDictionary<PlaceholderSourceKind, IPlaceholderResolver> _resolvers;
    private readonly ISecretStore? _secretStore;
    private readonly ISecretEncryptionService? _encryption;
    private readonly IModuleConfigStore? _moduleConfigStore;
    private readonly IPromptCatalog? _promptCatalog;
    private readonly IReadOnlyList<IRuntimePlaceholderProvider> _runtimeProviders;
    private readonly ISystemSettingsStore? _systemSettings;
    private readonly TimeProvider _clock;

    /// <summary>
    /// Creates the service over the registry and the resolvers; the secret store and encryption are optional.
    /// </summary>
    public DefaultPlaceholderTextSubstitutionService(
        IPlaceholderRegistry registry,
        IEnumerable<IPlaceholderResolver> resolvers,
        ISecretStore? secretStore = null,
        ISecretEncryptionService? encryption = null,
        IModuleConfigStore? moduleConfigStore = null,
        IEnumerable<IRuntimePlaceholderProvider>? runtimeProviders = null,
        IPromptCatalog? promptCatalog = null,
        ISystemSettingsStore? systemSettings = null,
        TimeProvider? clock = null)
    {
        _systemSettings = systemSettings;
        _clock = clock ?? TimeProvider.System;
        _registry = registry;
        _resolvers = resolvers.ToDictionary(r => r.Source);
        _secretStore = secretStore;
        _encryption = encryption;
        _moduleConfigStore = moduleConfigStore;
        _promptCatalog = promptCatalog;
        _runtimeProviders = runtimeProviders?.ToArray() ?? Array.Empty<IRuntimePlaceholderProvider>();
    }

    /// <summary>
    /// Creates the service with the resolvers for fixed values, environment variables and tool results.
    /// </summary>
    public static DefaultPlaceholderTextSubstitutionService CreateDefault(
        IPlaceholderRegistry? registry,
        IToolCallPipeline? toolPipeline,
        ISecretStore? secretStore = null,
        ISecretEncryptionService? encryption = null,
        IModuleConfigStore? moduleConfigStore = null,
        IEnumerable<IRuntimePlaceholderProvider>? runtimeProviders = null,
        IPromptCatalog? promptCatalog = null,
        ISystemSettingsStore? systemSettings = null,
        TimeProvider? clock = null) =>
        new(
            registry ?? new InMemoryPlaceholderRegistry(),
            [
                new FixedValuePlaceholderResolver(),
                new EnvironmentVariablePlaceholderResolver(),
                new ToolResultPlaceholderResolver(toolPipeline ?? RefusingToolCallPipeline.Instance)
            ],
            secretStore,
            encryption,
            moduleConfigStore,
            runtimeProviders,
            promptCatalog,
            systemSettings,
            clock);

    /// <inheritdoc />
    public async ValueTask<string> SubstituteAsync(
        string? text,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("${{", StringComparison.Ordinal))
        {
            return text ?? string.Empty;
        }

        return await SubstituteCoreAsync(
            text,
            context,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            depth: 0,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<string> SubstituteCoreAsync(
        string text,
        PlaceholderResolutionContext context,
        HashSet<string> promptStack,
        int depth,
        CancellationToken cancellationToken)
    {
        var matches = PlaceholderPattern().Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var lastIndex = 0;

        foreach (Match match in matches)
        {
            result.Append(text, lastIndex, match.Index - lastIndex);

            var name = match.Groups[1].Value;
            var resolved = await ResolvePlaceholderAsync(
                name,
                context,
                promptStack,
                depth,
                cancellationToken).ConfigureAwait(false);
            result.Append(resolved ?? match.Value);

            lastIndex = match.Index + match.Length;
        }

        result.Append(text, lastIndex, text.Length - lastIndex);
        return result.ToString();
    }

    private async ValueTask<string?> ResolvePlaceholderAsync(
        string name,
        PlaceholderResolutionContext context,
        HashSet<string> promptStack,
        int depth,
        CancellationToken cancellationToken)
    {
        if (context.Cache.TryGetValue(name, out var cached))
        {
            return cached;
        }

        string? resolved;
        if (context.Trust == PlaceholderTrust.Untrusted)
        {
            // Untrusted text sees only run-context values. Everything else stays literal, including
            // secrets, module configuration, prompts, configured and tool-backed placeholders.
            resolved = await ResolveSystemPlaceholderAsync(name, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            resolved = await ResolvePromptPlaceholderAsync(name, context, promptStack, depth, cancellationToken)
                ?? await ResolveModuleConfigPlaceholderAsync(name, context, cancellationToken)
                ?? await ResolveSecretPlaceholderAsync(name, context, cancellationToken)
                ?? await ResolveSystemPlaceholderAsync(name, context, cancellationToken).ConfigureAwait(false)
                ?? await ResolveRuntimePlaceholderAsync(name, context, cancellationToken)
                ?? await ResolveConfiguredPlaceholderAsync(name, context, cancellationToken);
        }

        context.Cache[name] = resolved;
        return resolved;
    }

    private async ValueTask<string?> ResolvePromptPlaceholderAsync(
        string name,
        PlaceholderResolutionContext context,
        HashSet<string> promptStack,
        int depth,
        CancellationToken cancellationToken)
    {
        if (_promptCatalog is null || !name.StartsWith("prompt:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var key = name["prompt:".Length..];
        if (depth >= PromptValidation.MaxExpansionDepth)
        {
            throw new PromptExpansionException(
                $"Prompt expansion exceeded the maximum depth of {PromptValidation.MaxExpansionDepth} at '{key}'.");
        }

        if (!promptStack.Add(key))
        {
            throw new PromptExpansionException($"Prompt expansion cycle detected at '{key}'.");
        }

        try
        {
            var prompt = await _promptCatalog.GetAsync(key, context.TenantId, cancellationToken)
                .ConfigureAwait(false);
            if (prompt is null || !prompt.IsEnabled)
            {
                return null;
            }

            return await SubstituteCoreAsync(
                prompt.Content,
                context,
                promptStack,
                depth + 1,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            promptStack.Remove(key);
        }
    }

    private async ValueTask<string?> ResolveRuntimePlaceholderAsync(
        string name,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        foreach (var provider in _runtimeProviders)
        {
            if (!provider.CanResolve(name))
            {
                continue;
            }

            var value = await provider.ResolveAsync(name, context, cancellationToken);
            if (value is not null)
            {
                return value;
            }
        }

        return null;
    }

    private async ValueTask<string?> ResolveModuleConfigPlaceholderAsync(
        string name, PlaceholderResolutionContext context, CancellationToken cancellationToken)
    {
        if (!name.StartsWith("module:", StringComparison.OrdinalIgnoreCase) || _moduleConfigStore == null)
        {
            return null;
        }

        var rest = name["module:".Length..];
        var dotIndex = rest.LastIndexOf('.');
        if (dotIndex < 0)
        {
            return null;
        }

        var moduleName = rest[..dotIndex];
        var parameterName = rest[(dotIndex + 1)..];
        var config = await _moduleConfigStore.GetAsync(
            context.TenantId, moduleName, parameterName, cancellationToken);

        // A secret parameter (an API key) is for the module only: placeholders are written without the secrets permission.
        if (config == null || config.IsSecret || string.IsNullOrEmpty(config.Value))
        {
            return null;
        }

        return config.Value;
    }

    private async ValueTask<string?> ResolveSecretPlaceholderAsync(
        string name, PlaceholderResolutionContext context, CancellationToken cancellationToken)
    {
        if (!name.StartsWith("secret:", StringComparison.OrdinalIgnoreCase) || _secretStore == null || _encryption == null)
        {
            return null;
        }

        var key = name["secret:".Length..];
        // The tokens of an OAuth-connected MCP server are for the host only: a placeholder can never read them.
        if (Lari.AI.Core.Integrations.OAuth.McpOAuthSecretKeys.IsReserved(key))
        {
            return null;
        }

        var secret = await _secretStore.GetAsync(context.TenantId, key, cancellationToken);
        if (secret == null)
        {
            return null;
        }

        try
        {
            return _encryption.Decrypt(secret.EncryptedValue, secret.Iv);
        }
        catch
        {
            return null;
        }
    }

    private async ValueTask<string?> ResolveSystemPlaceholderAsync(
        string name, PlaceholderResolutionContext context, CancellationToken cancellationToken)
    {
        switch (name.ToLowerInvariant())
        {
            case "date":
                return (await LocalNowAsync(context, cancellationToken).ConfigureAwait(false)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            case "time":
                return (await LocalNowAsync(context, cancellationToken).ConfigureAwait(false)).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            case "timehour":
                // Whole hours only: a prompt that states the hour keeps its text, and so its prompt cache, for sixty minutes.
                return (await LocalNowAsync(context, cancellationToken).ConfigureAwait(false)).ToString("HH':00'", System.Globalization.CultureInfo.InvariantCulture);
            case "utcnow":
                return _clock.GetUtcNow().ToString("O");
            default:
                return ResolveRunContextPlaceholder(name, context);
        }
    }

    private static string? ResolveRunContextPlaceholder(string name, PlaceholderResolutionContext context) =>
        name.ToLowerInvariant() switch
        {
            "userid" => context.UserId,
            "sessionid" => context.SessionId,
            "tenantid" => context.TenantId,
            "runid" => context.RunId.Value.ToString(),
            "agentid" => context.AgentId.Value.ToString(),
            "agentname" => context.AgentName,
            "approvalgranted" => context.ApprovalGranted.ToString().ToLowerInvariant(),
            _ => null
        };

    /// <summary>The current time on the calendar of the tenant's time zone (UTC when the tenant has none or it cannot be read).</summary>
    private async ValueTask<DateTimeOffset> LocalNowAsync(PlaceholderResolutionContext context, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (_systemSettings is null || string.IsNullOrWhiteSpace(context.TenantId))
        {
            return now;
        }

        try
        {
            var settings = await _systemSettings.GetAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
            return TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(settings.Presentation.TimeZone));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return now;
        }
    }

    private async ValueTask<string?> ResolveConfiguredPlaceholderAsync(
        string name, PlaceholderResolutionContext context, CancellationToken cancellationToken)
    {
        var definition = await _registry.GetAsync(name, context.TenantId, cancellationToken);
        if (definition is null || !_resolvers.TryGetValue(definition.Source, out var resolver))
        {
            return null;
        }

        return await resolver.ResolveAsync(definition, context, cancellationToken);
    }
}
