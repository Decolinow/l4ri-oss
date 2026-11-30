using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Pipeline;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// Runs hook actions: a tool call, or a command from the allowlist for tenants that may author command hooks.
/// </summary>
public sealed class DefaultHookExecutor : IHookExecutor
{
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    private readonly IToolCallPipeline _toolPipeline;
    private readonly TimeSpan _commandTimeout;
    private readonly HookCommandAllowlist _commandAllowlist;
    private readonly HookAuthoringOptions? _authoringOptions;

    /// <summary>
    /// Creates the executor. <paramref name="commandTimeout"/> limits a command; the allowlist and the authoring options default to empty, which refuses command hooks.
    /// </summary>
    public DefaultHookExecutor(
        IToolCallPipeline toolPipeline,
        TimeSpan? commandTimeout = null,
        HookCommandAllowlist? commandAllowlist = null,
        HookAuthoringOptions? authoringOptions = null)
    {
        _toolPipeline = toolPipeline;
        _commandTimeout = commandTimeout ?? DefaultCommandTimeout;
        _commandAllowlist = commandAllowlist ?? HookCommandAllowlist.Empty;
        _authoringOptions = authoringOptions;
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
    {
        switch (action.Type)
        {
            case HookActionType.ExecuteTool:
                await ExecuteToolAsync(action, context, @event, cancellationToken);
                break;
            case HookActionType.BashCommand:
            case HookActionType.Script:
                // Command hooks are opt-in per tenant (Runtime:Hooks:CommandHookTenants). A tenant removed from the list
                // after authoring a hook no longer runs it; the hook service logs the failure and skips the hook.
                if (_authoringOptions is not null
                    && !_authoringOptions.AllowsCommandHooks(context.Request.TenantId))
                {
                    throw new InvalidOperationException(
                        $"Hook command '{action.Target}' was not run because the tenant is not listed in Runtime:Hooks:CommandHookTenants.");
                }

                // The target names an operator-registered command. Shell text in agent data is refused.
                if (!_commandAllowlist.TryResolve(action.Target, out var command))
                {
                    throw new InvalidOperationException(
                        $"Hook command '{action.Target}' is not in the host's command allowlist and was not run.");
                }

                await ExecuteCommandAsync(command, cancellationToken);
                break;
        }
    }

    private async Task ExecuteToolAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken)
    {
        var argumentsJson = action.Arguments != null
            ? JsonSerializer.Serialize(action.Arguments)
            : "{}";

        var invocationContext = new ToolInvocationContext(
            Guid.NewGuid().ToString(),
            action.Target,
            argumentsJson,
            context.RunId,
            context.Request.TenantId)
        {
            UserId = context.Request.UserId
        };

        // Hook tools run outside the agent loop, so they pass the same pipeline as tool calls issued by the model:
        // authorization, approval, the per-tool time limit and a bounded result.
        var prepared = await _toolPipeline.PrepareAsync(
            new ToolCallRequest(invocationContext, ToolCallOrigin.Hook),
            cancellationToken);
        switch (prepared.Status)
        {
            case ToolCallStatus.Ready:
                break;
            case ToolCallStatus.NotVisible:
                // A hook that names a tool nobody registered does nothing.
                return;
            case ToolCallStatus.Denied:
                throw new InvalidOperationException(
                    prepared.Reason ?? $"Access denied for hook tool '{action.Target}'.");
            case ToolCallStatus.ApprovalRequired:
                throw new InvalidOperationException(
                    $"Hook tool '{action.Target}' requires approval and was not run.");
            default:
                throw new InvalidOperationException(
                    prepared.Message ?? $"Hook tool '{action.Target}' was not run.");
        }

        var outcome = await _toolPipeline.InvokeAsync(prepared, cancellationToken);
        if (outcome.Error is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        // A tool that reports its own failure (bad arguments for the tool, a refused operation) returns an error result instead
        // of throwing. The hook did not do its job, so it is a failed hook; the run is not affected (the hook service logs and skips).
        if (outcome.Result.IsError)
        {
            var detail = string.IsNullOrWhiteSpace(outcome.Result.Response)
                ? outcome.Result.ErrorCode ?? "the tool returned an error"
                : outcome.Result.Response;
            throw new InvalidOperationException($"Hook tool '{action.Target}' returned an error: {detail}");
        }
    }

    private async Task ExecuteCommandAsync(string command, CancellationToken cancellationToken)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var fileName = isWindows ? "cmd.exe" : "/bin/bash";
        var arguments = isWindows ? $"/c \"{command}\"" : $"-c \"{command}\"";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();

        // Both pipes must be drained while the process runs; otherwise a command that writes
        // more than the pipe buffer blocks forever and never exits.
        var stdoutDrain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        var stderrDrain = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_commandTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillProcessTree(process);
            // The drains end with the killed process; their results are no longer needed.
            _ = Task.WhenAll(stdoutDrain, stderrDrain);
            throw new InvalidOperationException(
                $"Hook command timed out after {_commandTimeout.TotalSeconds:0} seconds and was terminated.");
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            throw;
        }

        await Task.WhenAll(stdoutDrain, stderrDrain);
        if (process.ExitCode != 0)
        {
            var errorOutput = (await stderrDrain).Trim();
            throw new InvalidOperationException(
                $"Hook command failed with exit code {process.ExitCode}."
                + (errorOutput.Length == 0 ? string.Empty : $" {Truncate(errorOutput, 500)}"));
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the check and the kill.
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";
}
