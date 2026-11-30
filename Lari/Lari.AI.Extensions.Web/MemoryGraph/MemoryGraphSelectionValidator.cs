using Lari.AI.Api.Controllers;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;

namespace Lari.AI.Extensions.Web.MemoryGraph;

/// <summary>The body of the memory graph extraction section of the tenant memory policy. Enumerations travel as text so a wrong value gets a clear answer.</summary>
/// <param name="Enabled"><c>inherit</c> (or empty), <c>on</c> or <c>off</c>.</param>
/// <param name="Provider">The provider module for the extraction; empty follows the host default.</param>
/// <param name="Model">The model of that provider; empty is the provider default model.</param>
/// <param name="VerificationProvider">The provider module for the verification pass; empty follows the host default, then the extraction provider.</param>
/// <param name="VerificationModel">The model of the verification provider.</param>
/// <param name="VerificationMode"><c>Off</c>, <c>Relations</c> or <c>All</c>; empty follows the host.</param>
/// <param name="MinConfidence">0 to 1; empty follows the host.</param>
public sealed record MemoryGraphExtractionPolicyRequest(
    string? Enabled = null,
    string? Provider = null,
    string? Model = null,
    string? VerificationProvider = null,
    string? VerificationModel = null,
    string? VerificationMode = null,
    double? MinConfidence = null);

/// <summary>The outcome of validating a memory graph extraction policy: the normalised policy, or a machine code and a message for a 400.</summary>
public sealed record MemoryGraphSelectionValidation(MemoryGraphExtractionPolicy? Policy, string? Code = null, string? Message = null)
{
    /// <summary>True when the policy was accepted (<see cref="Policy"/> is set); otherwise <c>Code</c> and <c>Message</c> say why.</summary>
    public bool IsValid => Policy is not null;
}

/// <summary>
/// Checks the provider and model choices of the memory graph extraction policy before they are saved, with the rules the agent editor
/// relies on: the provider must be a registered model provider module, enabled for the tenant and usable (its client resolves); the
/// model must be one the provider module lists (its live catalog, else its price list). A provider whose catalog cannot be read at all
/// accepts any model name, because there is nothing to compare it with.
/// </summary>
public sealed class MemoryGraphSelectionValidator(
    IChatClientProvider chatClients,
    IModuleRegistry modules,
    IModuleEnablementStore enablement,
    IServiceProvider services)
{
    /// <summary>
    /// Validates and normalises a graph extraction policy request: the enabled switch, the verification mode, the minimum confidence, the name
    /// lengths, and the provider and model of the extraction and of the verification pass (provider registered, enabled for the tenant and
    /// usable; model listed by the provider when its catalog can be read). A refusal is returned with a machine code, not thrown.
    /// </summary>
    /// <param name="tenantId">The tenant whose module enablement is checked.</param>
    /// <param name="request">The extraction section to validate.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The normalised policy, or the code and message of the refusal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    public async ValueTask<MemoryGraphSelectionValidation> ValidateAsync(
        string tenantId, MemoryGraphExtractionPolicyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var enabled = MemoryGraphExtractionSwitch.Inherit;
        var enabledText = request.Enabled?.Trim();
        if (!string.IsNullOrEmpty(enabledText) && (enabledText.All(char.IsDigit) || !Enum.TryParse(enabledText, ignoreCase: true, out enabled)))
        {
            return Invalid("invalid_enabled", "enabled must be inherit, on or off.");
        }

        MemoryGraphVerificationMode? mode = null;
        var modeText = request.VerificationMode?.Trim();
        if (!string.IsNullOrEmpty(modeText))
        {
            if (!Enum.TryParse<MemoryGraphVerificationMode>(modeText, ignoreCase: true, out var parsed) || modeText.All(char.IsDigit))
            {
                return Invalid("invalid_verification_mode", "verificationMode must be Off, Relations or All.");
            }

            mode = parsed;
        }

        if (request.MinConfidence is < 0 or > 1 || request.MinConfidence is { } value && double.IsNaN(value))
        {
            return Invalid("invalid_min_confidence", "minConfidence must be between 0 and 1.");
        }

        var provider = Clean(request.Provider);
        var model = Clean(request.Model);
        var verificationProvider = Clean(request.VerificationProvider);
        var verificationModel = Clean(request.VerificationModel);
        if (provider?.Length > MemoryGraphExtractionPolicy.MaxNameLength
            || model?.Length > MemoryGraphExtractionPolicy.MaxNameLength
            || verificationProvider?.Length > MemoryGraphExtractionPolicy.MaxNameLength
            || verificationModel?.Length > MemoryGraphExtractionPolicy.MaxNameLength)
        {
            return Invalid("invalid_selection", $"Provider and model names must be at most {MemoryGraphExtractionPolicy.MaxNameLength} characters.");
        }

        var extraction = await CheckAsync(tenantId, provider, model, "", cancellationToken);
        if (extraction.Error is not null)
        {
            return extraction.Error;
        }

        var verification = await CheckAsync(tenantId, verificationProvider, verificationModel, "verification ", cancellationToken);
        if (verification.Error is not null)
        {
            return verification.Error;
        }

        return new MemoryGraphSelectionValidation(
            new MemoryGraphExtractionPolicy(
                enabled, extraction.Provider, extraction.Model, verification.Provider, verification.Model, mode, request.MinConfidence));
    }

    private async ValueTask<(string? Provider, string? Model, MemoryGraphSelectionValidation? Error)> CheckAsync(
        string tenantId, string? provider, string? model, string label, CancellationToken cancellationToken)
    {
        if (provider is null)
        {
            return model is null
                ? (null, null, null)
                : (null, null, Invalid(
                    "model_needs_provider", $"Choose the {label}provider before the {label}model: a model belongs to its provider."));
        }

        var module = modules.ListRegistered().FirstOrDefault(candidate =>
            candidate.Category == ModuleCategory.ModelProvider
            && (candidate.Name.Equals(provider, StringComparison.OrdinalIgnoreCase)
                || candidate.DisplayName.Equals(provider, StringComparison.OrdinalIgnoreCase)));
        if (module is null)
        {
            return (null, null, Invalid("unknown_provider", $"The {label}provider '{provider}' is not a model provider module of this host."));
        }

        if (!(await enablement.GetAsync(tenantId, module.Name, cancellationToken)).IsEnabled)
        {
            return (null, null, Invalid("provider_not_enabled", $"The {label}provider '{module.Name}' is not enabled for this tenant."));
        }

        Microsoft.Extensions.AI.IChatClient? client;
        try
        {
            client = await chatClients.GetClientAsync(module.Name, tenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            client = null;
        }

        if (client is null)
        {
            return (null, null, Invalid(
                "provider_not_configured", $"The {label}provider '{module.Name}' is enabled but has no usable configuration for this tenant."));
        }

        if (model is not null)
        {
            var known = await ListModelsAsync(client, module.Name, cancellationToken);
            if (known.Count > 0 && !known.Any(candidate => candidate.Id.Equals(model, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, null, Invalid("unknown_model", $"The {label}model '{model}' is not a model of the provider '{module.Name}'."));
            }

            model = known.FirstOrDefault(candidate => candidate.Id.Equals(model, StringComparison.OrdinalIgnoreCase))?.Id ?? model;
        }

        return (module.Name, model, null);
    }

    private async ValueTask<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        Microsoft.Extensions.AI.IChatClient client, string moduleName, CancellationToken cancellationToken)
    {
        IReadOnlyList<LariModelInfo> models = [];
        try
        {
            if (client is ILariModelProvider modelProvider)
            {
                models = await modelProvider.ListModelsAsync(cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The live catalog is unavailable: the price list of the provider stands in for it, as in the agent editor.
        }

        if (models.Count == 0)
        {
            try
            {
                models = await KnownProviderModels.ListChatModelsAsync(services, moduleName, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                models = [];
            }
        }

        return models;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static MemoryGraphSelectionValidation Invalid(string code, string message) => new(null, code, message);
}
