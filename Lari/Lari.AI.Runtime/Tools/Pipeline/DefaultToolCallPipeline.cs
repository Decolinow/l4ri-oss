using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Reflection;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// The one path a tool call takes: resolve, validate, authorize, approve, limit, invoke, bound, record.
/// Which stages run for a call is decided by the <see cref="ToolCallRequest"/>, not by who asks.
/// </summary>
public sealed class DefaultToolCallPipeline : IToolCallPipeline
{
    private const string StepType = "tool-call";

    private readonly IToolInvoker _invoker;
    private readonly IToolRegistry? _registry;
    private readonly ILariAuthorizationService _authorization;
    private readonly IRunStepIdempotencyStore _steps;
    private readonly IToolOutputMaterializer _materializer;
    private readonly RuntimeLimits _limits;
    private readonly ToolCallLimiter _limiter;

    /// <summary>Creates the pipeline.</summary>
    public DefaultToolCallPipeline(
        IToolInvoker invoker,
        IToolRegistry? registry,
        ILariAuthorizationService authorization,
        IRunStepIdempotencyStore steps,
        IToolOutputMaterializer materializer,
        RuntimeLimits limits,
        TimeProvider? clock = null)
    {
        _limiter = new ToolCallLimiter(clock);
        _invoker = invoker;
        _registry = registry;
        _authorization = authorization;
        _steps = steps;
        _materializer = materializer;
        _limits = limits;
    }

    /// <inheritdoc />
    public async ValueTask<PreparedToolCall> PrepareAsync(
        ToolCallRequest request,
        CancellationToken cancellationToken = default)
    {
        var invocation = request.Invocation;
        var name = invocation.ToolName;

        // A model can emit a function name that was never offered to it (a stale prompt, a compromised provider, a tool it
        // saw in another tenant). Resolving such a name from the process-wide registry would make hidden tools callable by
        // name, so the call fails closed before any lookup.
        if (request.VisibleToolNames is { } visible
            && !visible.Any(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)))
        {
            var message = request.Agent is { } agent
                ? $"Tool '{name}' is not enabled for agent '{agent.Name}' in this run."
                : $"Tool '{name}' is not enabled for this run.";
            return new PreparedToolCall(request, ToolCallStatus.NotVisible, null, message)
            {
                Reason = "tool_not_visible"
            };
        }

        // The registry is the live policy and schema authority. Agent definitions can be cached snapshots and must not
        // override a tenant-specific change such as RequiresApproval or Risk.
        var descriptor = await ResolveDescriptorAsync(request, cancellationToken).ConfigureAwait(false);

        // Validation, authorization and approval all depend on the descriptor, so a call without one does not run.
        if (descriptor is null)
        {
            return new PreparedToolCall(
                request,
                ToolCallStatus.NotVisible,
                null,
                $"Tool '{name}' is not registered or not enabled for this run.")
            {
                Reason = "tool_descriptor_unavailable"
            };
        }

        // A background tool is recorded as a durable action by the model loop and run by the background executor. Any other origin
        // (a hook, a placeholder, a plan, the CLI bridge) waits for a result inside its own flow, so it could only run the tool inline:
        // refused here, before anything runs, whoever the caller is.
        if (descriptor.ExecutionMode == ToolExecutionMode.Background
            && request.Origin is not (ToolCallOrigin.ModelLoop or ToolCallOrigin.BackgroundExecutor))
        {
            return new PreparedToolCall(
                request,
                ToolCallStatus.NotVisible,
                descriptor,
                $"Tool '{name}' runs in the background and cannot be called from {request.Origin}; it was not run.")
            {
                Reason = "background_tool_origin"
            };
        }

        // Arguments are validated before authorization and approval: a call that is going to fail regardless is rejected
        // before it costs a human approval round-trip.
        // A descriptor without a schema (one saved on an agent) is checked against its flat parameters, left open to
        // extra arguments as it always was.
        var schema = descriptor.InputSchemaJson ?? ToolSchemaFromParameters.Build(descriptor.Parameters, closed: false);
        var problems = ToolArgumentValidator.Validate(schema, invocation.Arguments);
        if (problems.Count > 0)
        {
            return new PreparedToolCall(
                request,
                ToolCallStatus.InvalidArguments,
                descriptor,
                $"Schema validation failed: {string.Join("; ", problems)}.")
            {
                Reason = string.Join("; ", problems)
            };
        }

        var decision = await _authorization.AuthorizeToolAsync(descriptor, invocation, cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            return new PreparedToolCall(
                request,
                ToolCallStatus.Denied,
                descriptor,
                $"Authorization denied: {decision.Reason}")
            {
                Reason = decision.Reason
            };
        }

        // Destructive and Privileged tools need a human decision even when the author forgot RequiresApproval.
        if (descriptor.EffectiveRequiresApproval)
        {
            if (request.Approval is not { } approval)
            {
                return new PreparedToolCall(
                    request,
                    ToolCallStatus.ApprovalRequired,
                    descriptor,
                    $"Tool '{name}' requires human approval.");
            }

            if (!approval.Approved)
            {
                var message = string.IsNullOrWhiteSpace(approval.Reason)
                    ? $"Tool call '{name}' ({invocation.ToolUseId}) was rejected by the reviewer."
                    : $"Tool call '{name}' ({invocation.ToolUseId}) was rejected by the reviewer: {approval.Reason}";
                return new PreparedToolCall(request, ToolCallStatus.ApprovalRejected, descriptor, message)
                {
                    Reason = approval.Reason,
                    DecidedBy = approval.DecidedBy
                };
            }

            request = request with
            {
                Invocation = invocation with { ApprovalGranted = true, ApprovedBy = approval.DecidedBy }
            };
        }

        return new PreparedToolCall(request, ToolCallStatus.Ready, descriptor, null);
    }

    /// <inheritdoc />
    public async ValueTask<ToolCallResult> InvokeAsync(
        PreparedToolCall prepared,
        CancellationToken cancellationToken = default)
    {
        var invocation = prepared.Request.Invocation;
        if (prepared.Status != ToolCallStatus.Ready)
        {
            return new ToolCallResult(
                prepared.Status,
                new ToolInvocationResult(invocation.ToolUseId, prepared.Message ?? string.Empty, IsError: true)
                {
                    ToolName = invocation.ToolName,
                    ErrorCode = CodeFor(prepared.Status),
                    IsRetryable = prepared.Status == ToolCallStatus.Limited
                },
                prepared.Descriptor);
        }

        // Limit stage. A refused call returns before the step store is touched, so a later retry of the same call can run.
        IDisposable? lease = null;
        if (prepared.Descriptor is { } limited
            && !_limiter.TryEnter(invocation.TenantId, limited, out lease, out _))
        {
            return new ToolCallResult(
                ToolCallStatus.Limited,
                new ToolInvocationResult(
                    invocation.ToolUseId,
                    $"Tool '{invocation.ToolName}' is rate limited for this tenant; try again later.",
                    IsError: true,
                    ToolName: invocation.ToolName)
                {
                    ErrorCode = ToolErrorCodes.Limited,
                    IsRetryable = true
                },
                prepared.Descriptor);
        }

        try
        {
            return await InvokeLimitedAsync(prepared, invocation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async ValueTask<ToolCallResult> InvokeLimitedAsync(
        PreparedToolCall prepared,
        ToolInvocationContext invocation,
        CancellationToken cancellationToken)
    {
        // The outcome of a begun step is always recorded, even after a cancellation or a timeout: a step left begun
        // would answer every later attempt with "already in progress". Only the writes that complete a step ignore
        // the caller's token.
        // A call that belongs to no run has no run to record against, so it is not recorded.
        var stepKey = invocation.RunId == AgentRunId.Empty ? null : BuildToolStepKey(invocation);
        if (stepKey is not null)
        {
            bool acquired;
            try
            {
                acquired = await _steps.TryBeginAsync(invocation.RunId, StepType, stepKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Nothing ran yet: the caller can tell this apart from a failure after the tool started.
                throw new ToolCallNotStartedException($"The step store could not begin the tool call: {exception.Message}", exception);
            }

            if (!acquired)
            {
                RunStepIdempotencyRecord? existing;
                try
                {
                    existing = await _steps.GetAsync(invocation.RunId, StepType, stepKey, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new ToolCallNotStartedException($"The step store could not read the tool call: {exception.Message}", exception);
                }

                return existing is { Completed: true }
                    ? new ToolCallResult(
                        ToolCallStatus.Completed,
                        new ToolInvocationResult(invocation.ToolUseId, existing.Response, IsError: existing.IsError, ToolName: invocation.ToolName),
                        prepared.Descriptor)
                    : new ToolCallResult(
                        ToolCallStatus.Limited,
                        new ToolInvocationResult(
                            invocation.ToolUseId,
                            "Tool call already in progress for this run and idempotency key.",
                            IsError: true,
                            ToolName: invocation.ToolName)
                        {
                            ErrorCode = ToolErrorCodes.Limited,
                            IsRetryable = true
                        },
                        prepared.Descriptor);
            }
        }

        ToolCallResult outcome;
        try
        {
            // Bound each individual call so one hung tool cannot silently consume the run-level budget.
            var effective = EffectiveTimeout(prepared.Descriptor, prepared.Request.ExecutionTimeout);
            using var timeout = effective > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            timeout?.CancelAfter(effective);

            var result = await _invoker.InvokeAsync(invocation, timeout?.Token ?? cancellationToken).ConfigureAwait(false);
            result = result with { ToolName = invocation.ToolName };

            // The result is bounded before it is recorded or shown, whoever asked for the call.
            result = result with
            {
                // A tool may raise its line limit or lower its character limit; the run's character budget is a ceiling.
                Response = await _materializer.MaterializeAsync(
                    invocation,
                    result.Response,
                    Math.Min(prepared.Request.MaxInlineCharacters, prepared.Descriptor?.MaxOutputCharacters ?? int.MaxValue),
                    prepared.Descriptor?.MaxOutputLines ?? ToolResponseLimits.DefaultMaxLines,
                    cancellationToken).ConfigureAwait(false)
            };

            outcome = new ToolCallResult(ToolCallStatus.Completed, result, prepared.Descriptor);
        }
        catch (Exception exception)
        {
            // A timeout is the per-call limit firing while the caller still wants the result.
            var timedOut = exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;
            outcome = new ToolCallResult(
                ToolCallStatus.Failed,
                new ToolInvocationResult(invocation.ToolUseId, $"Error: {exception.Message}", IsError: true)
                {
                    ToolName = invocation.ToolName,
                    ErrorCode = timedOut ? ToolErrorCodes.Timeout : ToolErrorCodes.ToolFailed,
                    IsRetryable = timedOut
                },
                prepared.Descriptor,
                exception);
        }

        if (stepKey is not null)
        {
            await _steps.CompleteAsync(
                invocation.RunId,
                StepType,
                stepKey,
                outcome.Result.Response,
                outcome.Result.IsError,
                CancellationToken.None).ConfigureAwait(false);
        }

        return outcome;
    }

    // The descriptor's own timeout applies, but never beyond the runtime's limit; with no runtime limit the descriptor decides.
    // Zero means no timeout.
    private TimeSpan EffectiveTimeout(ToolDescriptor? descriptor, TimeSpan? requestTimeout = null)
    {
        // A call that runs outside the model turn (a background action) is not bound by the turn's per-call limit.
        if (requestTimeout is { } detached && detached > TimeSpan.Zero)
        {
            return descriptor?.Timeout is { } declared && declared > TimeSpan.Zero ? declared : detached;
        }

        var runtimeLimit = _limits.MaxIndividualToolDuration;
        if (descriptor?.Timeout is { } own && own > TimeSpan.Zero)
        {
            return runtimeLimit > TimeSpan.Zero && runtimeLimit < own ? runtimeLimit : own;
        }

        return runtimeLimit > TimeSpan.Zero ? runtimeLimit : TimeSpan.Zero;
    }

    private static string? CodeFor(ToolCallStatus status)
        => status switch
        {
            ToolCallStatus.NotVisible => ToolErrorCodes.NotVisible,
            ToolCallStatus.InvalidArguments => ToolErrorCodes.InvalidArguments,
            ToolCallStatus.Denied => ToolErrorCodes.Denied,
            ToolCallStatus.ApprovalRequired => ToolErrorCodes.ApprovalRequired,
            ToolCallStatus.ApprovalRejected => ToolErrorCodes.ApprovalRejected,
            ToolCallStatus.Limited => ToolErrorCodes.Limited,
            ToolCallStatus.Failed => ToolErrorCodes.ToolFailed,
            _ => null
        };

    private static string BuildToolStepKey(ToolInvocationContext context)
        => !string.IsNullOrWhiteSpace(context.ToolUseId)
            ? context.ToolUseId
            : $"{context.ToolName}:{context.Arguments}";

    private async ValueTask<ToolDescriptor?> ResolveDescriptorAsync(ToolCallRequest request, CancellationToken cancellationToken)
    {
        var name = request.Invocation.ToolName;
        if (_registry is not null)
        {
            var live = await _registry.GetDescriptorAsync(name, request.Invocation.TenantId, cancellationToken).ConfigureAwait(false);
            if (live is not null)
            {
                return live;
            }

            // Known to a registry but not available to this tenant: the saved snapshot must not bring it back.
            if (await _registry.GetDescriptorAsync(name, cancellationToken).ConfigureAwait(false) is not null)
            {
                return null;
            }
        }

        return request.Agent?.Tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}
