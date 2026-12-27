using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Host-resolved process configuration for one execution attempt.</summary>
public sealed record CliExecutionPlan(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    string Prompt,
    TimeSpan Timeout)
{
    /// <summary>Releases the attempt workspace and credentials after the process has ended.</summary>
    public Func<ValueTask>? Cleanup { get; init; }

    /// <summary>When set, the final answer must be JSON that satisfies this schema or the attempt fails.</summary>
    public System.Text.Json.Nodes.JsonNode? OutputSchema { get; init; }

    /// <summary>The attachments copied into the workspace for this attempt.</summary>
    public IReadOnlyList<CliStagedAttachment> Attachments { get; init; } = [];

    /// <summary>True when this attempt continues an external CLI session instead of replaying the transcript.</summary>
    public bool Resumed { get; init; }

    /// <summary>Called once the process has ended with the CLI's session id (when reported) and whether the attempt succeeded.</summary>
    public Func<string?, bool, ValueTask>? Completed { get; init; }
}

/// <summary>
/// Resolves an authorized attempt, including its isolated workspace, credentials,
/// conversation context, policy, and budget controls.
/// </summary>
public interface ICliExecutionPlanResolver
{
    /// <summary>
    /// Resolves the plan of the attempt: workspace, credentials, conversation context, policy and budget controls.
    /// </summary>
    ValueTask<CliExecutionPlan> ResolveAsync(AgentExecutionContext context, CancellationToken cancellationToken);
}

/// <summary>Adapts the CLI process runner to the runtime event stream.</summary>
public sealed class CliAgentExecutionBackend : IAgentExecutionBackend, IBudgetContainmentProbe
{
    private readonly CliExecutionRunner _runner;
    private readonly ICliExecutionPlanResolver _resolver;

    /// <summary>
    /// Creates a backend for one CLI kind. Throws <see cref="ArgumentException"/> when <paramref name="executionKind"/> is not Claude Code, Codex or OpenCode.
    /// </summary>
    public CliAgentExecutionBackend(string executionKind, CliExecutionRunner runner, ICliExecutionPlanResolver resolver)
    {
        if (executionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
            throw new ArgumentException("Unsupported CLI execution kind.", nameof(executionKind));
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(resolver);
        ExecutionKind = executionKind;
        _runner = runner;
        _resolver = resolver;
    }

    /// <inheritdoc />
    public string ExecutionKind { get; }

    /// <inheritdoc />
    public BudgetContainment Assess(AgentExecutionContext context) =>
        (_resolver as IBudgetContainmentProbe)?.Assess(context) ?? default;

    /// <inheritdoc />
    public AttemptAllowanceLimits AllowanceLimits(AgentExecutionContext context) =>
        (_resolver as IBudgetContainmentProbe)?.AllowanceLimits(context) ?? default;

    /// <inheritdoc />
    public async IAsyncEnumerable<string> ExecuteAsync(
        AgentExecutionContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var plan = await _resolver.ResolveAsync(context, cancellationToken);
        var session = new System.Runtime.CompilerServices.StrongBox<string?>();
        var succeeded = false;
        try
        {
            var answer = plan.OutputSchema is null ? null : new System.Text.StringBuilder();
            await foreach (var text in ExecutePlanAsync(plan, context.Usage, session, cancellationToken))
            {
                answer?.Append(text);
                yield return text;
            }

            // The text has already streamed; a violation still fails the run so callers never treat it as a success.
            if (plan.OutputSchema is not null && JsonSchemaSubset.Validate(plan.OutputSchema, answer!.ToString()) is { } violation)
                throw new Lari.AI.Core.Shared.Errors.LariException(Lari.AI.Core.Shared.Errors.LariErrorCategory.ProviderError,
                    "The CLI output did not match the declared output schema. " + violation);
            succeeded = true;
        }
        finally
        {
            // A callback that fails (for example a session store that is down) must not leave the listener and the workspace behind.
            // A paused attempt is not a finished one, but its session (when the CLI named one) is kept for the resume.
            try { if (plan.Completed is not null) await plan.Completed(session.Value, succeeded || context.Usage?.Pause is not null); }
            finally { if (plan.Cleanup is not null) await plan.Cleanup(); }
        }
    }

    private async IAsyncEnumerable<string> ExecutePlanAsync(
        CliExecutionPlan plan,
        AgentExecutionUsage? usage,
        System.Runtime.CompilerServices.StrongBox<string?> session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A pause cancels the process exactly like a cap breach; the exception below tells the runtime why it ended.
        usage?.OnPause(() => { try { stop.Cancel(); } catch (ObjectDisposedException) { } });
        // The metering gateway ends the attempt the same way when it refuses a call for lack of allowance.
        usage?.OnLimitReached(() => { try { stop.Cancel(); } catch (ObjectDisposedException) { } });
        var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        async Task ExecuteProcessAsync()
        {
            try
            {
                var result = await _runner.RunAsync(ExecutionKind, plan.Executable, plan.Arguments, plan.WorkingDirectory,
                    plan.Environment, plan.Prompt, (text, token) => queue.Writer.WriteAsync(text, token),
                    plan.Timeout, stop.Token,
                    usage is null ? null : reported =>
                    {
                        // With the metering gateway every model call is already counted there; the CLI's own figure would count it twice.
                        if (usage.GatewayMetered) return;
                        usage.Report(reported);
                        // Stop the process as soon as a reported total passes the cap; the exception below carries the breach.
                        if (usage.LimitExceeded) stop.Cancel();
                    },
                    // Known as soon as the CLI names it, so a paused attempt that is cancelled can still keep its session.
                    id => session.Value = id);
                session.Value = result.SessionId;
                usage?.SetFinishReason(result.FinishReason);
                // An operation that needs approval ended the attempt even if the process managed to finish: the run waits.
                queue.Writer.TryComplete(usage is { Pause: not null } && !usage.LimitExceeded ? new CliAttemptPausedException() : null);
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(usage is { LimitExceeded: true }
                    ? new Lari.AI.Core.Shared.Errors.LariException(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded,
                        "The attempt reached its token cap and was stopped.")
                    : usage is { Pause: not null }
                        ? new CliAttemptPausedException()
                        : ex);
            }
        }

        var process = ExecuteProcessAsync();
        try
        {
            await foreach (var text in queue.Reader.ReadAllAsync(cancellationToken))
                yield return text;
            await process;
        }
        finally
        {
            await stop.CancelAsync();
            await process;
        }
    }
}
