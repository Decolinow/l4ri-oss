using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Reduces a message list to fit a token budget (the <c>maxTokens</c> argument) before it is
/// sent to a model. Implementations range from the default, zero-cost
/// extractive/truncating strategy to one that asks a model to produce a real
/// summary of the dropped history.
/// </summary>
/// <remarks>
/// This is a Runtime-level abstraction, not a <c>Lari.AI.Core</c> port: it is
/// parameterized by <see cref="RuntimeContextBudget"/>, which is runtime
/// configuration (character ratios, per-model overrides), not a domain
/// contract other bounded contexts need to depend on.
/// </remarks>
public interface IContextCompactor
{
    /// <summary>
    /// Compacts <paramref name="messages"/>. <paramref name="tenantId"/> is the run's tenant: a compactor that calls
    /// a model must use that tenant's client and must not share summaries across tenants.
    /// </summary>
    ValueTask<IReadOnlyList<ChatMessage>> CompactAsync(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        RuntimeContextBudget budget,
        ITokenCounter tokenCounter,
        string? tenantId,
        CancellationToken cancellationToken);
}
