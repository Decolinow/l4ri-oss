using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>Where an effective memory graph setting comes from.</summary>
public static class MemoryGraphSettingSources
{
    /// <summary>The tenant memory policy.</summary>
    public const string Policy = "policy";

    /// <summary>The host configuration (<c>Memory:Graph:*</c>).</summary>
    public const string Host = "host";

    /// <summary>Nothing was chosen: the default chat provider of the tenant (and its default model) serves.</summary>
    public const string TenantDefault = "tenant-default";
}

/// <summary>
/// The provider and model names one pass of the extraction was asked for, with where the choice comes from. A null
/// <see cref="Provider"/> means the default chat provider of the tenant (for the verification pass: the extraction provider).
/// </summary>
public sealed record MemoryGraphSelection(string? Provider, string? Model, string Source)
{
    /// <summary>Whether a provider or a model was chosen.</summary>
    public bool IsSet => !string.IsNullOrWhiteSpace(Provider) || !string.IsNullOrWhiteSpace(Model);
}

/// <summary>
/// What the extraction does for one tenant after the tenant memory policy was laid over the host configuration. No chat client is
/// resolved here; see <see cref="IMemoryGraphSettingsResolver.ResolveTargetsAsync"/>.
/// </summary>
/// <param name="HostEnabled">The master switch <c>Memory:Graph:Enabled</c>.</param>
/// <param name="PolicySwitch">What the tenant policy says (inherit, on or off).</param>
/// <param name="Enabled">The effective switch: the host must be on, and the tenant policy must not say off.</param>
/// <param name="Extraction">The extraction provider and model: policy, then host, then the tenant default provider.</param>
/// <param name="Verification">The verification provider and model; <paramref name="VerificationInheritsExtraction"/> is true when none is configured.</param>
public sealed record MemoryGraphTenantSettings(
    bool HostEnabled,
    MemoryGraphExtractionSwitch PolicySwitch,
    bool Enabled,
    MemoryGraphSelection Extraction,
    MemoryGraphSelection Verification,
    bool VerificationInheritsExtraction,
    MemoryGraphVerificationMode VerificationMode,
    string VerificationModeSource,
    double MinConfidence,
    string MinConfidenceSource,
    MemoryGraphSelection HostExtraction,
    MemoryGraphSelection HostVerification,
    MemoryGraphExtractionPolicy Policy);

/// <summary>A chat client with the model id it is asked for (<see cref="ChatOptions.ModelId"/>); a null client means the extraction client.</summary>
public sealed record MemoryGraphCallTarget(IChatClient? Client, string? ModelId, string Source);

/// <summary>
/// The clients of one extraction. <see cref="Extraction"/> is the policy choice when it is usable, else the host default;
/// <see cref="ExtractionFallback"/> is the host default the extraction retries with when a call to the policy choice fails.
/// <see cref="Verification"/> is null when no verification provider or model is configured (the verification then uses the target
/// that served the extraction).
/// </summary>
public sealed record MemoryGraphTargets(
    MemoryGraphCallTarget Extraction,
    MemoryGraphCallTarget? ExtractionFallback,
    MemoryGraphCallTarget? Verification,
    MemoryGraphCallTarget? VerificationFallback);

/// <summary>Lays the tenant memory policy over the host configuration of the memory graph.</summary>
public interface IMemoryGraphSettingsResolver
{
    /// <summary>The effective settings of a tenant. A policy that cannot be read is logged and treated as "inherit the host".</summary>
    ValueTask<MemoryGraphTenantSettings> GetAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// The chat clients of the settings. A policy provider that has no usable client for the tenant (not registered, not enabled, not
    /// configured) is logged and replaced by the host default. Returns null when not even the host default has a client.
    /// </summary>
    ValueTask<MemoryGraphTargets?> ResolveTargetsAsync(MemoryGraphTenantSettings settings, string tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// Default <see cref="IMemoryGraphSettingsResolver"/>. Order for every choice: the tenant memory policy, then the host
/// (<c>Memory:Graph:*</c>), then the default chat provider of the tenant. The host switch <c>Memory:Graph:Enabled</c> is the master:
/// a policy can switch the extraction off for a tenant, never on when the host has it off.
/// </summary>
public sealed class MemoryGraphSettingsResolver(
    IMemoryGraphChatClientResolver clients,
    MemoryGraphOptions options,
    IMemoryPolicyStore? policies = null,
    ILogger? logger = null) : IMemoryGraphSettingsResolver
{
    /// <inheritdoc />
    public async ValueTask<MemoryGraphTenantSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
    {
        var policy = await ReadPolicyAsync(tenantId, cancellationToken);
        var hostExtraction = new MemoryGraphSelection(
            Normalize(options.Extraction.ChatClient),
            Normalize(options.Extraction.Model),
            string.IsNullOrWhiteSpace(options.Extraction.ChatClient) && string.IsNullOrWhiteSpace(options.Extraction.Model)
                ? MemoryGraphSettingSources.TenantDefault
                : MemoryGraphSettingSources.Host);
        var hostVerification = new MemoryGraphSelection(
            Normalize(options.Verification.ChatClient),
            Normalize(options.Verification.Model),
            MemoryGraphSettingSources.Host);

        var extraction = hostExtraction;
        var policyProvider = Normalize(policy.Provider);
        var policyModel = Normalize(policy.Model);
        if (policyProvider is not null || policyModel is not null)
        {
            // A model belongs to its provider: the host model is never combined with a provider the policy chose.
            extraction = new MemoryGraphSelection(
                policyProvider ?? hostExtraction.Provider,
                policyModel ?? (policyProvider is null ? hostExtraction.Model : null),
                MemoryGraphSettingSources.Policy);
        }

        var verification = hostVerification;
        var policyVerificationProvider = Normalize(policy.VerificationProvider);
        var policyVerificationModel = Normalize(policy.VerificationModel);
        if (policyVerificationProvider is not null || policyVerificationModel is not null)
        {
            verification = new MemoryGraphSelection(
                policyVerificationProvider ?? hostVerification.Provider,
                policyVerificationModel ?? (policyVerificationProvider is null ? hostVerification.Model : null),
                MemoryGraphSettingSources.Policy);
        }

        var inherits = !verification.IsSet;
        if (inherits)
        {
            verification = new MemoryGraphSelection(extraction.Provider, extraction.Model, extraction.Source);
        }

        var modeFromPolicy = policy.VerificationMode is not null;
        var confidenceFromPolicy = policy.MinConfidence is >= 0 and <= 1;
        return new MemoryGraphTenantSettings(
            options.Enabled,
            policy.Enabled,
            options.Enabled && policy.Enabled != MemoryGraphExtractionSwitch.Off,
            extraction,
            verification,
            inherits,
            policy.VerificationMode ?? options.Verification.Mode,
            modeFromPolicy ? MemoryGraphSettingSources.Policy : MemoryGraphSettingSources.Host,
            confidenceFromPolicy ? policy.MinConfidence!.Value : options.Extraction.MinConfidence,
            confidenceFromPolicy ? MemoryGraphSettingSources.Policy : MemoryGraphSettingSources.Host,
            hostExtraction,
            hostVerification,
            policy);
    }

    /// <inheritdoc />
    public async ValueTask<MemoryGraphTargets?> ResolveTargetsAsync(
        MemoryGraphTenantSettings settings, string tenantId, CancellationToken cancellationToken)
    {
        var host = await clients.ResolveAsync(settings.HostExtraction.Provider, tenantId, cancellationToken);
        var hostTarget = host is null ? null : new MemoryGraphCallTarget(host, settings.HostExtraction.Model, settings.HostExtraction.Source);

        var extraction = hostTarget;
        MemoryGraphCallTarget? fallback = null;
        if (settings.Extraction.Source == MemoryGraphSettingSources.Policy)
        {
            var client = settings.Extraction.Provider is null || settings.Extraction.Provider == settings.HostExtraction.Provider
                ? host
                : await ResolveExactAsync(settings.Extraction.Provider, tenantId, cancellationToken);
            if (client is null)
            {
                logger?.LogWarning(
                    "The memory graph extraction provider chosen by the memory policy of tenant {TenantId} is not usable; the host default serves.",
                    tenantId);
            }
            else
            {
                var policyTarget = new MemoryGraphCallTarget(client, settings.Extraction.Model, MemoryGraphSettingSources.Policy);
                if (hostTarget is not null && !SameTarget(policyTarget, hostTarget))
                {
                    fallback = hostTarget;
                }

                extraction = policyTarget;
            }
        }

        if (extraction is null)
        {
            return null;
        }

        MemoryGraphCallTarget? verification = null;
        MemoryGraphCallTarget? verificationFallback = null;
        if (!settings.VerificationInheritsExtraction)
        {
            var hostVerification = await ResolveVerificationAsync(settings.HostVerification, tenantId, exact: false, cancellationToken);
            verification = hostVerification;
            if (settings.Verification.Source == MemoryGraphSettingSources.Policy)
            {
                var policyVerification = await ResolveVerificationAsync(settings.Verification, tenantId, exact: true, cancellationToken);
                if (policyVerification is null)
                {
                    logger?.LogWarning(
                        "The memory graph verification provider chosen by the memory policy of tenant {TenantId} is not usable; the host default serves.",
                        tenantId);
                }
                else
                {
                    verification = policyVerification;
                    verificationFallback = hostVerification is not null && !SameTarget(policyVerification, hostVerification)
                        ? hostVerification
                        : null;
                }
            }
        }

        return new MemoryGraphTargets(extraction, fallback, verification, verificationFallback);
    }

    /// <summary>The verification target of a selection; a selection without provider uses the extraction client (null client) with its own model.</summary>
    private async ValueTask<MemoryGraphCallTarget?> ResolveVerificationAsync(
        MemoryGraphSelection selection, string tenantId, bool exact, CancellationToken cancellationToken)
    {
        if (!selection.IsSet)
        {
            return null;
        }

        if (selection.Provider is null)
        {
            return new MemoryGraphCallTarget(null, selection.Model, selection.Source);
        }

        var client = exact
            ? await ResolveExactAsync(selection.Provider, tenantId, cancellationToken)
            : await clients.ResolveAsync(selection.Provider, tenantId, cancellationToken);
        return client is null ? null : new MemoryGraphCallTarget(client, selection.Model, selection.Source);
    }

    private async ValueTask<IChatClient?> ResolveExactAsync(string provider, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await clients.ResolveExactAsync(provider, tenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning("The memory graph chat provider {Provider} could not be resolved ({ExceptionType}).", provider, exception.GetType().Name);
            return null;
        }
    }

    private async ValueTask<MemoryGraphExtractionPolicy> ReadPolicyAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (policies is null || string.IsNullOrWhiteSpace(tenantId))
        {
            return MemoryGraphExtractionPolicy.Inherit;
        }

        try
        {
            var governance = await policies.GetAsync(tenantId, cancellationToken);
            return governance.GraphExtraction ?? MemoryGraphExtractionPolicy.Inherit;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(
                "The memory policy of tenant {TenantId} could not be read ({ExceptionType}); the host settings of the memory graph apply.",
                tenantId,
                exception.GetType().Name);
            return MemoryGraphExtractionPolicy.Inherit;
        }
    }

    private static bool SameTarget(MemoryGraphCallTarget left, MemoryGraphCallTarget right)
        => ReferenceEquals(left.Client, right.Client)
           && string.Equals(left.ModelId, right.ModelId, StringComparison.Ordinal);

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
