using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>Lists the chat models of a provider.</summary>
public interface ILariModelProvider
{
    /// <summary>Lists the chat models.</summary>
    Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A model provider that offers more than one kind of model (chat and embedding, or chat and image) and can list one kind
/// on request. <see cref="ILariModelProvider.ListModelsAsync"/> keeps listing the chat models. <c>kind</c> is one of
/// <see cref="Lari.AI.Core.Billing.Catalog.PricingKinds.All"/>; an unknown or unsupported kind yields an empty list.
/// </summary>
public interface ILariKindModelProvider : ILariModelProvider
{
    /// <summary>
    /// Lists the models of one kind (a value of <see cref="Lari.AI.Core.Billing.Catalog.PricingKinds.All"/>); an unknown or unsupported kind yields an empty list.
    /// </summary>
    Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default);
}
