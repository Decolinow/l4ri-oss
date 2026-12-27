using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>What the pipeline does with a call whose before-tool hook failed (threw, or did not answer in time).</summary>
public enum BeforeToolHookFailureMode
{
    /// <summary>The call is refused. The default: a broken guard never lets a call through by accident.</summary>
    Deny,

    /// <summary>The call goes on as if the hook had allowed it.</summary>
    Allow,

    /// <summary>The call waits for the approval of a person.</summary>
    RequireApproval,
}

/// <summary>Settings of the before-tool hooks.</summary>
public sealed class BeforeToolHookOptions
{
    /// <summary>The time a hook that declares none may take to answer. Defaults to 5 seconds.</summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>What a hook that throws or does not answer in time counts as. Defaults to <see cref="BeforeToolHookFailureMode.Deny"/>.</summary>
    public BeforeToolHookFailureMode OnFailure { get; set; } = BeforeToolHookFailureMode.Deny;
}

/// <summary>The combined answer of every before-tool hook that applies to a call.</summary>
/// <param name="Verdict">The strongest verdict: deny, then require approval, then allow.</param>
/// <param name="Reason">The reason of the hook that decided; <c>null</c> for an allow.</param>
/// <param name="HookName">The hook that decided; <c>null</c> for an allow.</param>
/// <param name="Failed">True when the verdict comes from a hook that threw or timed out.</param>
public sealed record BeforeToolHookOutcome(BeforeToolVerdict Verdict, string? Reason, string? HookName, bool Failed = false)
{
    /// <summary>No hook objected.</summary>
    public static BeforeToolHookOutcome Allowed { get; } = new(BeforeToolVerdict.Allow, null, null);
}

/// <summary>
/// Asks the registered <see cref="IBeforeToolHook"/>s about a call, one at a time, each under its own time limit. The first deny ends
/// the question; an approval request from any hook is kept while the others are still asked, so a later deny wins.
/// </summary>
public sealed class BeforeToolHookRunner
{
    private readonly IBeforeToolHook[] _hooks;
    private readonly BeforeToolHookOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the runner.</summary>
    public BeforeToolHookRunner(
        IEnumerable<IBeforeToolHook>? hooks,
        BeforeToolHookOptions? options = null,
        ILogger? logger = null)
    {
        _hooks = hooks?.ToArray() ?? [];
        _options = options ?? new BeforeToolHookOptions();
        if (_options.DefaultTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.DefaultTimeout, "DefaultTimeout must be positive.");
        }

        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>True when at least one hook is registered.</summary>
    public bool HasHooks => _hooks.Length > 0;

    /// <summary>Asks every hook that applies to <paramref name="tool"/>.</summary>
    public async ValueTask<BeforeToolHookOutcome> EvaluateAsync(
        ToolDescriptor tool,
        ToolInvocationContext invocation,
        AgentDefinition? agent,
        string origin,
        CancellationToken cancellationToken = default)
    {
        BeforeToolHookOutcome? approval = null;
        var context = new BeforeToolHookContext(tool, invocation, agent, origin);
        foreach (var hook in _hooks)
        {
            if (!hook.AppliesTo(tool))
            {
                continue;
            }

            var outcome = await AskAsync(hook, context, cancellationToken).ConfigureAwait(false);
            switch (outcome.Verdict)
            {
                case BeforeToolVerdict.Deny:
                    return outcome;
                case BeforeToolVerdict.RequireApproval:
                    approval ??= outcome;
                    break;
            }
        }

        return approval ?? BeforeToolHookOutcome.Allowed;
    }

    private async ValueTask<BeforeToolHookOutcome> AskAsync(
        IBeforeToolHook hook,
        BeforeToolHookContext context,
        CancellationToken cancellationToken)
    {
        var limit = hook.Timeout is { } declared && declared > TimeSpan.Zero ? declared : _options.DefaultTimeout;
        using var hookCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hookCts.CancelAfter(limit);
        try
        {
            var decision = await hook.EvaluateAsync(context, hookCts.Token).ConfigureAwait(false) ?? BeforeToolHookDecision.Allow;
            LariDiagnostics.RecordHookExecution("completed", "before_tool");
            return decision.Verdict == BeforeToolVerdict.Allow
                ? BeforeToolHookOutcome.Allowed
                : new BeforeToolHookOutcome(decision.Verdict, decision.Reason, hook.Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var timedOut = exception is OperationCanceledException;
            LariDiagnostics.RecordHookExecution(timedOut ? "timeout" : "failed", "before_tool");
            _logger.LogWarning(
                exception,
                "Before-tool hook {HookName} {Problem} for tool {ToolName}; the call is treated as {Mode}.",
                hook.Name,
                timedOut ? $"did not answer within {limit.TotalSeconds:0.##} seconds" : "failed",
                context.Tool.Name,
                _options.OnFailure);
            var reason = timedOut
                ? $"The check '{hook.Name}' did not answer in time."
                : $"The check '{hook.Name}' could not be completed.";
            return _options.OnFailure switch
            {
                BeforeToolHookFailureMode.Allow => BeforeToolHookOutcome.Allowed,
                BeforeToolHookFailureMode.RequireApproval => new BeforeToolHookOutcome(BeforeToolVerdict.RequireApproval, reason, hook.Name, Failed: true),
                _ => new BeforeToolHookOutcome(BeforeToolVerdict.Deny, reason, hook.Name, Failed: true),
            };
        }
    }
}
