using Lari.AI.Core.Observability.Domain;

namespace Lari.AI.Core.Observability.Ports;

/// <summary>Reports the state of the host.</summary>
public interface ILariStatusService
{
    /// <summary>Returns the current status.</summary>
    ValueTask<LariSystemStatus> GetStatusAsync(CancellationToken ct = default);
}
