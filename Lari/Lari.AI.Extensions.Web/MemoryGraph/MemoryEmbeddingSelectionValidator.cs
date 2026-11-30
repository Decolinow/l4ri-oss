using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;

namespace Lari.AI.Extensions.Web.MemoryGraph;

/// <summary>The body of the embedding section of the tenant memory policy. An empty field follows the host default.</summary>
/// <param name="Module">The embedding module (a model provider that offers embeddings); empty follows <c>Rag:DefaultEmbeddingModule</c>.</param>
/// <param name="Model">The embedding model of that module; empty is the module's own model.</param>
/// <param name="Dimensions">The length of the vectors the model returns (1 to 8192); empty follows <c>Memory:EmbeddingDimensions</c>.</param>
public sealed record MemoryEmbeddingPolicyRequest(string? Module = null, string? Model = null, int? Dimensions = null);

/// <summary>The outcome of validating an embedding policy: the normalised policy, or a machine code and a message for a 400.</summary>
public sealed record MemoryEmbeddingSelectionValidation(MemoryEmbeddingPolicy? Policy, string? Code = null, string? Message = null)
{
    /// <summary>True when the policy was accepted (<see cref="Policy"/> is set); otherwise <c>Code</c> and <c>Message</c> say why.</summary>
    public bool IsValid => Policy is not null;
}

/// <summary>
/// Checks the embedding choices of the tenant memory policy before they are saved: the module must be a registered model provider module
/// that has an embedding generator, enabled for the tenant; the model name is length-bounded (a module does not publish a catalog of its
/// embedding models, so the name is not compared with one); the dimensions must be inside the range the vector tier supports.
/// </summary>
public sealed class MemoryEmbeddingSelectionValidator(
    IModuleRegistry modules,
    IModuleEnablementStore enablement,
    IEnumerable<IEmbeddingGeneratorFactory> factories)
{
    /// <summary>
    /// Validates and normalises an embedding policy request: trims the names, refuses names over the maximum length, dimensions outside the
    /// supported range, and a module that is not a model provider module with an embedding generator or is not enabled for the tenant. A refusal
    /// is returned (codes <c>invalid_embedding</c>, <c>invalid_dimensions</c>, <c>unknown_embedding_module</c>, <c>embedding_module_not_enabled</c>),
    /// not thrown.
    /// </summary>
    /// <param name="tenantId">The tenant whose module enablement is checked.</param>
    /// <param name="request">The embedding section to validate.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The normalised policy, or the code and message of the refusal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    public async ValueTask<MemoryEmbeddingSelectionValidation> ValidateAsync(
        string tenantId, MemoryEmbeddingPolicyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var module = Clean(request.Module);
        var model = Clean(request.Model);
        if (module?.Length > MemoryEmbeddingPolicy.MaxNameLength || model?.Length > MemoryEmbeddingPolicy.MaxNameLength)
        {
            return Invalid("invalid_embedding", $"The module and the model names must be at most {MemoryEmbeddingPolicy.MaxNameLength} characters.");
        }

        if (request.Dimensions is { } dimensions && (dimensions < MemoryEmbeddingPolicy.MinDimensions || dimensions > MemoryEmbeddingPolicy.MaxDimensions))
        {
            return Invalid(
                "invalid_dimensions",
                $"dimensions must be between {MemoryEmbeddingPolicy.MinDimensions} and {MemoryEmbeddingPolicy.MaxDimensions}.");
        }

        if (module is not null)
        {
            var descriptor = modules.ListRegistered().FirstOrDefault(candidate =>
                candidate.Category == ModuleCategory.ModelProvider
                && (candidate.Name.Equals(module, StringComparison.OrdinalIgnoreCase)
                    || candidate.DisplayName.Equals(module, StringComparison.OrdinalIgnoreCase))
                && factories.Any(factory => factory.ModuleName.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase)));
            if (descriptor is null)
            {
                return Invalid("unknown_embedding_module", $"'{module}' is not an embedding module of this host.");
            }

            if (!(await enablement.GetAsync(tenantId, descriptor.Name, cancellationToken)).IsEnabled)
            {
                return Invalid("embedding_module_not_enabled", $"The embedding module '{descriptor.Name}' is not enabled for this tenant.");
            }

            module = descriptor.Name;
        }

        return new MemoryEmbeddingSelectionValidation(new MemoryEmbeddingPolicy(module, model, request.Dimensions));
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static MemoryEmbeddingSelectionValidation Invalid(string code, string message) => new(null, code, message);
}
