using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// The result of one CLI process.
/// </summary>
/// <param name="Output">The response text.</param>
/// <param name="SessionId">The session id the CLI reported; <c>null</c> when it reported none.</param>
public sealed record CliExecutionResult(string Output, string? SessionId)
{
    /// <summary><c>length</c> when the CLI reported that the answer was cut at the output or context limit; otherwise <c>null</c>.</summary>
    public string? FinishReason { get; init; }
}

/// <summary>
/// Projects JSONL observations into response text while the host-supervised
/// process runs. The caller remains responsible for lifecycle and persistence.
/// </summary>
public sealed class CliExecutionRunner(CliProcessSupervisor supervisor, Microsoft.Extensions.Logging.ILogger<CliExecutionRunner>? logger = null)
{
    /// <summary>
    /// Runs the CLI process to the end, passing its text to <paramref name="onText"/>, and returns the output. The process is stopped after <paramref name="timeout"/> or on cancellation.
    /// </summary>
    public async Task<CliExecutionResult> RunAsync(
        string kind,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string prompt,
        Func<string, CancellationToken, ValueTask> onText,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Action<Lari.AI.Core.Billing.Domain.TokenUsage>? onUsage = null,
        Action<string>? onSession = null)
    {
        if (kind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
            throw new ArgumentException("Unsupported CLI execution kind.", nameof(kind));
        ArgumentNullException.ThrowIfNull(onText);

        var output = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? session = null;
        var completed = false;
        var failed = false;
        var malformed = 0;
        var sawFinalStep = false;
        // The answer stopped at the output or context limit (the last model message or step says so).
        var cutOff = false;
        string? lastFinish = null;
        string? errorCode = null;
        string? diagnostics = null;
        // Claude Code: the usage of the model messages seen so far (a finished message plus the one in flight). It is only billed when the attempt
        // ends without the final result line (a pause for an approval, a cap, a cancel), so tokens already spent are not lost.
        var finishedMessages = new Lari.AI.Core.Billing.Domain.TokenUsage(0, 0, 0, 0);
        Lari.AI.Core.Billing.Domain.TokenUsage? currentMessage = null;
        var finalUsageSeen = false;
        Lari.AI.Core.Billing.Domain.TokenUsage? Provisional()
        {
            if (currentMessage is null && finishedMessages.TotalTokens == 0) return null;
            var current = currentMessage ?? new Lari.AI.Core.Billing.Domain.TokenUsage(0, 0, 0, 0);
            return new Lari.AI.Core.Billing.Domain.TokenUsage(
                finishedMessages.InputTokens + current.InputTokens, finishedMessages.OutputTokens + current.OutputTokens,
                (finishedMessages.CacheReadTokens ?? 0) + (current.CacheReadTokens ?? 0), (finishedMessages.CacheWriteTokens ?? 0) + (current.CacheWriteTokens ?? 0));
        }

        // Stdout is never logged. The scrubbed stderr tail is logged at warning level, and only for an attempt that fails.
        LariException Fail(string message)
        {
            if (diagnostics is { Length: > 0 })
                logger?.LogWarning("CLI stderr tail. Kind={Kind} Tail={Tail}", kind, diagnostics);
            return new LariException(LariErrorCategory.ProviderError, message);
        }

        // A damaged line is tolerated but never silent: its count (never its content, stdout is not logged) is a warning, so a CLI whose stream
        // drifts shows up in the host log before it crosses the limit.
        void LogMalformed()
        {
            if (malformed > 0) logger?.LogWarning("CLI stream skipped malformed lines. Kind={Kind} Count={Count}", kind, malformed);
        }

        var process = supervisor.RunAsync(executable, arguments, workingDirectory, environment, prompt,
            async (line, token) =>
            {
                // CLIs may print banners or warnings on stdout; only JSON objects are events.
                if (!line.AsSpan().TrimStart().StartsWith("{")) return;
                CliObservation? observation;
                try { observation = CliEventParser.Parse(kind, line); }
                catch (System.Text.Json.JsonException)
                {
                    // One damaged line is skipped; a stream that is mostly damaged is not a CLI worth trusting.
                    if (++malformed > 20)
                    {
                        LogMalformed();
                        throw new LariException(LariErrorCategory.ProviderError, "CLI execution failed (malformed_output).");
                    }
                    return;
                }
                if (observation is null) return;
                // Claude Code names why each of its own messages (not a subagent's) and the whole turn stopped; the last one counts.
                if (kind == AgentExecutionKinds.ClaudeCode && observation.FinishReason is { } stopReason
                    && (observation.Kind != "message.delta" || observation.Id is null))
                    cutOff = stopReason is "max_tokens" or "model_context_window_exceeded";
                if (observation.MessageUsage is { } messageUsage)
                {
                    if (observation.Kind == "message.start")
                    {
                        if (currentMessage is not null)
                            finishedMessages = new Lari.AI.Core.Billing.Domain.TokenUsage(
                                finishedMessages.InputTokens + currentMessage.InputTokens, finishedMessages.OutputTokens + currentMessage.OutputTokens,
                                (finishedMessages.CacheReadTokens ?? 0) + (currentMessage.CacheReadTokens ?? 0),
                                (finishedMessages.CacheWriteTokens ?? 0) + (currentMessage.CacheWriteTokens ?? 0));
                        currentMessage = messageUsage;
                    }
                    else if (currentMessage is not null)
                        // message_delta repeats the cumulative figures of the message; a part it leaves out keeps the value of message_start.
                        currentMessage = new Lari.AI.Core.Billing.Domain.TokenUsage(
                            Math.Max(currentMessage.InputTokens, messageUsage.InputTokens), Math.Max(currentMessage.OutputTokens, messageUsage.OutputTokens),
                            Math.Max(currentMessage.CacheReadTokens ?? 0, messageUsage.CacheReadTokens ?? 0),
                            Math.Max(currentMessage.CacheWriteTokens ?? 0, messageUsage.CacheWriteTokens ?? 0));
                    return;
                }
                // Reported as observed, so an attempt that fails afterwards is still accounted.
                if (observation.Usage is not null) { finalUsageSeen = true; onUsage?.Invoke(observation.Usage); }
                if (observation.Kind == "session")
                {
                    session = observation.Id;
                    if (session is not null) onSession?.Invoke(session);
                    return;
                }
                if (kind == AgentExecutionKinds.OpenCode && observation.ItemType is not null)
                    session ??= observation.ItemType;
                if (observation.Kind is "turn.failed" or "error")
                {
                    failed = true;
                    errorCode ??= observation.ErrorCode;
                }
                if (observation.Kind == "turn.completed") completed = true;
                if (kind == AgentExecutionKinds.OpenCode && observation.Kind == "step_start")
                    sawFinalStep = cutOff = false;
                if (kind == AgentExecutionKinds.OpenCode && observation.Kind == "step_finish")
                {
                    lastFinish = observation.FinishReason;
                    cutOff = observation.FinishReason is "length";
                    sawFinalStep = observation.FinishReason is "stop" or "length";
                }

                string? text = null;
                if (kind == AgentExecutionKinds.ClaudeCode)
                {
                    // Subagent text has a parent tool ID and belongs to a separate trace.
                    if (observation.Kind == "text.delta" && observation.Id is null)
                        text = observation.Text;
                    else if (observation.Kind == "turn.completed" && output.Length == 0)
                        text = observation.Text;
                }
                else if (kind == AgentExecutionKinds.Codex && observation.Kind == "item.completed"
                    && observation.ItemType == "agent_message" && observation.Id is not null && seen.Add(observation.Id))
                    text = observation.Text;
                else if (kind == AgentExecutionKinds.OpenCode && observation.Kind == "text"
                    && observation.Id is not null && seen.Add(observation.Id))
                    text = observation.Text;

                if (!string.IsNullOrEmpty(text))
                {
                    output.Append(text);
                    await onText(text, token);
                }
            }, timeout, cancellationToken, tail => diagnostics = tail);
        int exitCode;
        try { exitCode = await process; }
        // The attempt was stopped (a pause for an approval, a cap or a cancel) before the CLI printed its final figures: what its stream
        // already showed was spent, so it is reported as provisional usage instead of being lost.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !finalUsageSeen)
        {
            if (Provisional() is { } spent) onUsage?.Invoke(spent);
            throw;
        }
        // The caller did not cancel, so the time limit ended the attempt.
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CliAttemptTimedOutException(timeout);
        }

        LogMalformed();
        if (!finalUsageSeen && Provisional() is { } provisional) { finalUsageSeen = true; onUsage?.Invoke(provisional); }
        if (exitCode != 0 || failed)
            throw Fail($"CLI execution failed ({errorCode ?? (exitCode != 0 ? "exit_" + exitCode : "failed")}).");
        if (kind == AgentExecutionKinds.OpenCode)
            completed = sawFinalStep && (output.Length > 0 || cutOff);
        // The reason string belongs to OpenCode; it is only reported (as an allow-listed code), never interpreted.
        if (kind == AgentExecutionKinds.OpenCode && lastFinish is not null and not ("stop" or "length"))
            throw Fail($"CLI execution failed (finish_{CliEventParser.SafeCode(lastFinish)}).");
        if (!completed)
            throw Fail("CLI execution ended without a confirmed result.");
        return new CliExecutionResult(output.ToString(), session) { FinishReason = cutOff ? "length" : null };
    }
}
