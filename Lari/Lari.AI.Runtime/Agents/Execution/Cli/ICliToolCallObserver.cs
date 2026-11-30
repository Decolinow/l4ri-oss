namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Implemented by the host's own tool gateway so that the typed workspace operations, which the workspace gateway handles itself,
/// still count against the run's tool-call limit and appear in its event stream like any other tool call.
/// </summary>
public interface ICliToolCallObserver
{
    /// <summary>Counts one call against the run's tool-call limit; false when the limit is reached.</summary>
    bool TryAdmit();

    /// <summary>Records a finished call for the run's event stream. Never receives file content or arguments.</summary>
    void Record(string callId, string toolName, string summary, bool isError);
}
