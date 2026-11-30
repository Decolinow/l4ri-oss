using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Estimates the size of the next model call of an agent from its definition; there is no shared last-observed value.</summary>
public interface IPreflightEstimator
{
    /// <summary>
    /// The estimate for a Lari-executed agent, or <c>null</c> for an agent whose call size the definition does not contain (a CLI agent: its
    /// hold is the size of the actual request).
    /// </summary>
    ValueTask<PreflightEstimate?> EstimateAsync(AgentDefinition agent, CancellationToken cancellationToken = default);
}
