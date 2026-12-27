using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Pipeline;
using System.Collections.Concurrent;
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

    private const int MaxConcurrentCommands = 4;
    private const int MaxErrorOutputCharacters = 4096;
    private static readonly TimeSpan CommandSlotWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PipeDrainGrace = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim CommandSlots = new(MaxConcurrentCommands, MaxConcurrentCommands);
    private static readonly string[] PosixInheritedVariables = ["PATH", "HOME", "LANG", "TZ"];
    private static readonly string[] WindowsInheritedVariables = ["PATH", "SystemRoot", "ComSpec", "PATHEXT", "TEMP", "TMP"];
    private const string PosixMinimalPath = "/usr/local/bin:/usr/bin:/bin";
    private const string MinimalPathVariable = "PATH";
    private const string WindowsRootVariable = "SystemRoot";

    private readonly IToolCallPipeline _toolPipeline;
    private readonly TimeSpan _commandTimeout;
    private readonly bool _commandTimeoutIsCeiling;
    private readonly HookCommandAllowlist _commandAllowlist;
    private readonly HookAuthoringOptions _authoringOptions;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _tenantSlots = new(StringComparer.OrdinalIgnoreCase);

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
        _commandTimeoutIsCeiling = commandTimeout.HasValue;
        _commandAllowlist = commandAllowlist ?? HookCommandAllowlist.Empty;
        _authoringOptions = authoringOptions ?? HookAuthoringOptions.Empty;
    }

    /// <inheritdoc />
    public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        => RunAsync(action, context, @event, CommandTimeoutFor(null), cancellationToken);

    /// <inheritdoc />
    public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, TimeSpan timeLimit, CancellationToken cancellationToken = default)
        => RunAsync(action, context, @event, CommandTimeoutFor(timeLimit), cancellationToken);

    // A command hook with a limit of its own is stopped by the caller at that limit. The 30 second default is for a command
    // that has none; a command timeout the host passed to the constructor is always a ceiling.
    internal TimeSpan CommandTimeoutFor(TimeSpan? callerLimit)
        => callerLimit is null || _commandTimeoutIsCeiling ? _commandTimeout : Timeout.InfiniteTimeSpan;

    private async Task RunAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, TimeSpan commandTimeout, CancellationToken cancellationToken)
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
                if (!_authoringOptions.AllowsCommandHooks(context.Request.TenantId))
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

                await ExecuteCommandAsync(command, context, @event, commandTimeout, cancellationToken);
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
            UserId = context.Request.UserId,
            PermissionCeiling = context.Request.PermissionCeiling
        };

        // Hook tools run outside the agent loop, so they pass the same pipeline as tool calls issued by the model:
        // authorization, approval, the per-tool time limit and a bounded result.
        var prepared = await _toolPipeline.PrepareAsync(
            new ToolCallRequest(invocationContext, ToolCallOrigin.Hook)
            {
                RequireApprovalForChanges = context.Request.RequireApprovalForChanges
            },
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

    private async Task ExecuteCommandAsync(string command, AgentExecutionContext context, AgentRunEvent @event, TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        // Command hooks are capped per tenant (a share of the host's slots) and per host: the next command waits for a slot for a
        // bounded time and is refused after that. The tenant slot is taken first, so a tenant that is at its share waits on itself
        // and does not hold a host slot that another tenant could use.
        var tenantId = context.Request.TenantId ?? string.Empty;
        var tenantSlots = _tenantSlots.GetOrAdd(tenantId, _ => new SemaphoreSlim(
            _authoringOptions.MaxConcurrentCommandsPerTenant, _authoringOptions.MaxConcurrentCommandsPerTenant));
        if (!await tenantSlots.WaitAsync(CommandSlotWait, cancellationToken))
        {
            throw new InvalidOperationException(
                $"Hook command was not run because {_authoringOptions.MaxConcurrentCommandsPerTenant} hook commands of this tenant are already running.");
        }

        try
        {
            if (!await CommandSlots.WaitAsync(CommandSlotWait, cancellationToken))
            {
                throw new InvalidOperationException(
                    $"Hook command was not run because {MaxConcurrentCommands} hook commands are already running on this host.");
            }

            try
            {
                await RunCommandAsync(command, context, @event, commandTimeout, cancellationToken);
            }
            finally
            {
                CommandSlots.Release();
            }
        }
        finally
        {
            tenantSlots.Release();
        }
    }

    private async Task RunCommandAsync(string command, AgentExecutionContext context, AgentRunEvent @event, TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // A fresh empty working folder for this command alone, deleted when it ends, so a command neither sees what an earlier one
        // left nor leaves anything for the next.
        var scratch = CreateScratchFolder();
        startInfo.WorkingDirectory = scratch;
        try
        {
            await RunInScratchAsync(startInfo, command, isWindows, context, @event, commandTimeout, cancellationToken);
        }
        finally
        {
            DeleteScratchFolder(scratch);
        }
    }

    private async Task RunInScratchAsync(
        ProcessStartInfo startInfo,
        string command,
        bool isWindows,
        AgentExecutionContext context,
        AgentRunEvent @event,
        TimeSpan commandTimeout,
        CancellationToken cancellationToken)
    {

        // On POSIX the command is one separate argument, so quotes inside it are not re-parsed. cmd.exe has its own
        // quoting rules and needs the command wrapped in quotes on the line.
        if (isWindows)
        {
            startInfo.Arguments = $"/c \"{command}\"";
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(command);
        }

        // The process starts with a minimal environment: the host's variables (provider keys, connection strings) are not inherited,
        // and neither is the host's PATH. A tenant that the operator listed in InheritHostEnvironmentTenants keeps the older
        // environment (PATH, HOME, LANG, TZ; on Windows PATH, SystemRoot, ComSpec, PATHEXT, TEMP, TMP).
        startInfo.Environment.Clear();
        if (_authoringOptions.InheritsHostEnvironment(context.Request.TenantId))
        {
            foreach (var name in isWindows ? WindowsInheritedVariables : PosixInheritedVariables)
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(value))
                {
                    startInfo.Environment[name] = value;
                }
            }
        }
        else
        {
            startInfo.Environment[MinimalPathVariable] = MinimalPath(isWindows);
            if (isWindows && Environment.GetEnvironmentVariable(WindowsRootVariable) is { Length: > 0 } systemRoot)
            {
                startInfo.Environment[WindowsRootVariable] = systemRoot;
            }
        }

        // A summary of the event, without any content of the run. The names are written by tenants and users, and cmd.exe
        // expands %VAR% before it parses the line, so the values carry no character the shells treat as syntax.
        startInfo.Environment["LARI_HOOK_EVENT_TYPE"] = @event.Type.ToString();
        startInfo.Environment["LARI_HOOK_RUN_ID"] = context.RunId.ToString();
        startInfo.Environment["LARI_HOOK_TENANT_ID"] = ShellSafe(context.Request.TenantId);
        startInfo.Environment["LARI_HOOK_AGENT_NAME"] = ShellSafe(@event.AgentName);
        startInfo.Environment["LARI_HOOK_SESSION_ID"] = ShellSafe(@event.SessionId);

        using var process = new Process { StartInfo = startInfo };

        process.Start();

        // On Windows the command and everything it starts is tied to a job that is killed when the hook ends, that cannot be left by
        // a child (no breakaway) and that has no access to the desktop, the clipboard or the user's handles. Elsewhere .NET offers
        // nothing without native calls, so only the tree of a running command is killed (see the hooks guide).
        using var job = Lari.AI.Runtime.Shared.Processes.ProcessTreeJob.Attach(process, restrictUserInterface: true);

        // The command gets no input: it reads the end of the stream at once.
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The command already exited and closed its end.
        }

        // Both pipes must be drained while the process runs; otherwise a command that writes
        // more than the pipe buffer blocks forever and never exits. The bytes are counted: past the cap the command is stopped.
        var outputLimit = new OutputLimit(_authoringOptions.MaxCommandOutputBytes);
        var stdoutDrain = DrainCountedAsync(process.StandardOutput.BaseStream, outputLimit, () => KillProcessTree(process));
        var stderrDrain = ReadCappedAsync(process.StandardError, MaxErrorOutputCharacters, outputLimit, () => KillProcessTree(process));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(commandTimeout);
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
                $"Hook command timed out after {commandTimeout.TotalSeconds:0} seconds and was terminated.");
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            throw;
        }

        // The shell has exited, but a child it started in the background can keep the pipes open for as long as it lives.
        // The wait for the last output is bounded so that such a child cannot hold one of the host's command slots.
        var errorOutput = string.Empty;
        try
        {
            await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(PipeDrainGrace, cancellationToken);
            errorOutput = (await stderrDrain).Trim();
        }
        catch (TimeoutException)
        {
            // The output that arrived is dropped; only the exit status decides the result.
        }

        if (outputLimit.Exceeded)
        {
            throw new InvalidOperationException(
                $"Hook command wrote more than {_authoringOptions.MaxCommandOutputBytes} bytes of output and was terminated.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Hook command failed with exit code {process.ExitCode}."
                + (errorOutput.Length == 0 ? string.Empty : $" {Truncate(errorOutput, 500)}"));
        }
    }

    private const int MaxEnvironmentValueCharacters = 128;

    // Letters, digits and . _ : @ / + = , - and the space stay; every other character (quotes, & | < > ^ % ! ( ) ; $ ` \ and
    // control characters) becomes an underscore, and the value is cut to a fixed length.
    private static string ShellSafe(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var length = Math.Min(value.Length, MaxEnvironmentValueCharacters);
        var builder = new System.Text.StringBuilder(length);
        for (var index = 0; index < length; index++)
        {
            var character = value[index];
            builder.Append(char.IsLetterOrDigit(character) || character is '.' or '_' or ':' or '@' or '/' or '+' or '=' or ',' or '-' or ' '
                ? character
                : '_');
        }

        return builder.ToString();
    }

    private static string MinimalPath(bool isWindows)
    {
        if (!isWindows)
        {
            return PosixMinimalPath;
        }

        var root = Environment.GetEnvironmentVariable(WindowsRootVariable);
        return string.IsNullOrEmpty(root) ? string.Empty : $"{Path.Combine(root, "System32")};{root}";
    }

    private string CreateScratchFolder()
    {
        var root = _authoringOptions.ScratchRoot ?? Path.Combine(Path.GetTempPath(), "lari-hooks");
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void DeleteScratchFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A process that outlived the hook can still hold a file; the empty folder is left for the host's temp cleanup.
        }
    }

    /// <summary>Counts the bytes of both pipes against one cap and tells the first reader that passes it.</summary>
    private sealed class OutputLimit(long maxBytes)
    {
        private long _total;
        private int _exceeded;

        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;

        /// <summary>Adds bytes; true exactly once, for the call that passes the cap.</summary>
        public bool Add(long bytes)
            => Interlocked.Add(ref _total, bytes) > maxBytes && Interlocked.Exchange(ref _exceeded, 1) == 0;
    }

    private static async Task DrainCountedAsync(Stream stream, OutputLimit limit, Action onExceeded)
    {
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
        {
            if (limit.Add(read))
            {
                onExceeded();
            }
        }
    }

    // Keeps the first characters and discards the rest while still draining the pipe.
    private static async Task<string> ReadCappedAsync(StreamReader reader, int maxCharacters, OutputLimit limit, Action onExceeded)
    {
        var builder = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
        {
            if (limit.Add(reader.CurrentEncoding.GetByteCount(buffer, 0, read)))
            {
                onExceeded();
            }

            var room = maxCharacters - builder.Length;
            if (room > 0)
            {
                builder.Append(buffer, 0, Math.Min(room, read));
            }
        }

        return builder.ToString();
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
