namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Ends a CLI attempt that stopped because an operation needs a person's approval. It is not a failure: the runtime catches
/// it, parks the run in <c>WaitingForApproval</c> and starts a new attempt on the same run once the approval is decided.
/// </summary>
public sealed class CliAttemptPausedException() : Exception("The attempt paused for an approval.");
