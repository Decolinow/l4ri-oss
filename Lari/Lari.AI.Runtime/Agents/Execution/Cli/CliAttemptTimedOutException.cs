namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>The CLI attempt ran past its time limit and its process was stopped. A caller's own cancellation is a different outcome.</summary>
public sealed class CliAttemptTimedOutException(TimeSpan limit)
    : TimeoutException($"The CLI attempt exceeded its time limit of {limit.TotalSeconds:0} seconds.");
