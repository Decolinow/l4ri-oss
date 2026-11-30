namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// How long the files of the agent workspace are kept: uploaded agent files (<c>Runtime:Tools:UploadRetentionHours</c>) and
/// materialized tool output (<c>Runtime:Tools:OutputRetentionHours</c>). Registered once by
/// <see cref="AgentExecutionRuntimeServiceExtensions.AddLariAgentExecutionRuntime"/> and used by the file store and the output
/// materializer, so the System status screen shows the value that is in force.
/// </summary>
/// <param name="UploadRetention">Uploaded agent files (and the run artifact records that describe them); at least one hour.</param>
/// <param name="OutputRetention">Tool output written to the workspace; at least one hour.</param>
public sealed record RuntimeToolRetentionOptions(TimeSpan UploadRetention, TimeSpan OutputRetention);
