using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// The model list of a media module (image, speech, video, avatar) that can read its provider's models. A media module has
/// no chat client to ask, so the adapter registers one of these next to its factories. The admin API resolves the module
/// parameters the way a client does (host configuration, tenant value, default) and passes them in, so the list is read with
/// the tenant's own credentials and never with a stored secret of another tenant.
/// </summary>
public interface IMediaModelCatalog
{
    /// <summary>The module id the catalog belongs to (for example <c>openai-media</c>).</summary>
    string ModuleName { get; }

    /// <summary>
    /// Lists the models of one kind (<see cref="Lari.AI.Core.Billing.Catalog.PricingKinds.All"/>), or the module's own
    /// kinds (the media models it generates with) when <paramref name="kind"/> is <see langword="null"/>. Each model carries
    /// its <c>Kind</c>. Throws a
    /// <see cref="Lari.AI.Core.Shared.Errors.LariException"/> when the provider cannot be reached or rejects the credential.
    /// </summary>
    Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config,
        string? kind,
        CancellationToken cancellationToken = default);
}
