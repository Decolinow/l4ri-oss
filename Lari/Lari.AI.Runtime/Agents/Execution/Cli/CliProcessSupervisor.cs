using System.Diagnostics;
using System.Text;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Runs a preconfigured executable and reads its JSONL output as it arrives.</summary>
public sealed class CliProcessSupervisor
{
    private readonly SemaphoreSlim? _gate;
    private readonly TimeSpan _queueWait;

    /// <param name="maxConcurrentProcesses">Most processes that may run at once; 0 means no limit.</param>
    /// <param name="queueWait">How long a run waits for a slot before it is refused (default 30 seconds).</param>
    public CliProcessSupervisor(int maxConcurrentProcesses = 0, TimeSpan? queueWait = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxConcurrentProcesses);
        _gate = maxConcurrentProcesses > 0 ? new SemaphoreSlim(maxConcurrentProcesses) : null;
        _queueWait = queueWait ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Starts a host-selected executable. The caller owns authorization, executable
    /// selection, sandboxing, and validation of the working directory and environment.
    /// </summary>
    public async Task<int> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string input,
        Func<string, CancellationToken, ValueTask> onOutput,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Action<string>? onDiagnostics = null)
    {
        // A parent that delegates keeps its slot while its child waits for one, so the wait is bounded and ends in a retryable
        // error instead of a deadlock.
        if (_gate is not null && !await _gate.WaitAsync(_queueWait, cancellationToken))
            throw new LariException(LariErrorCategory.RateLimited, "Too many CLI attempts are running. Try again later.");
        try
        {
            return await RunProcessAsync(executable, arguments, workingDirectory, environment, input, onOutput, timeout, cancellationToken, onDiagnostics);
        }
        finally
        {
            _gate?.Release();
        }
    }

    private static async Task<int> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string input,
        Func<string, CancellationToken, ValueTask> onOutput,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<string>? onDiagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(onOutput);
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("The executable path must be absolute.", nameof(executable));
        if (!Path.IsPathFullyQualified(workingDirectory) || !Directory.Exists(workingDirectory))
            throw new ArgumentException("The working directory must be an existing absolute path.", nameof(workingDirectory));
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;

        // A CLI that was written moments ago can be briefly busy for exec; ProcessStart retries only that case.
        using var process = await Lari.AI.Runtime.Shared.Processes.ProcessStart.StartAsync(start, cancellationToken);
        // On Windows, everything the CLI starts is killed when the run ends, including a child that outlived its parent.
        using var tree = Lari.AI.Runtime.Shared.Processes.ProcessTreeJob.Attach(process);
        try
        {
            var stdout = ReadOutputAsync(process.StandardOutput, onOutput, token);
            var stderr = DrainErrorAsync(process.StandardError, token);
            var stdin = WriteInputAsync(process.StandardInput, input, token);
            var exited = process.WaitForExitAsync(token);
            // Observe read failures immediately so a process blocked on a full pipe
            // is stopped even when it has not exited.
            var pending = new List<Task> { stdout, stderr, stdin, exited };
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).WaitAsync(token);
                await finished;
                pending.Remove(finished);
            }
            // The tail of stderr is only reported, already scrubbed, to a caller that asks for it.
            if (onDiagnostics is not null && await stderr is { Length: > 0 } tail)
                onDiagnostics(CliDiagnosticScrubber.Scrub(tail, environment));
            return process.ExitCode;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task WriteInputAsync(StreamWriter writer, string input, CancellationToken cancellationToken)
    {
        try
        {
            await writer.WriteAsync(input.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            // The process closed its input; its exit code tells the story.
        }
        finally
        {
            try { writer.Close(); }
            catch (IOException) { }
        }
    }

    private static async Task ReadOutputAsync(StreamReader reader, Func<string, CancellationToken, ValueTask> callback, CancellationToken cancellationToken)
    {
        const int maxLineLength = 1_000_000;
        const long maxCharacters = 50_000_000;
        var buffer = new char[4096];
        var line = new StringBuilder();
        long total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            total += read;
            if (total > maxCharacters) throw new InvalidDataException("CLI output exceeded the allowed size.");
            for (var index = 0; index < read; index++)
            {
                var character = buffer[index];
                if (character == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    if (line.Length > 0) await callback(line.ToString(), cancellationToken);
                    line.Clear();
                }
                else
                {
                    line.Append(character);
                    if (line.Length > maxLineLength) throw new InvalidDataException("CLI output line exceeded the allowed size.");
                }
            }
        }
        if (line.Length > 0) await callback(line.ToString(), cancellationToken);
    }

    private static async Task<string> DrainErrorAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        const int tailCharacters = 4000;
        var tail = new StringBuilder();
        var buffer = new char[4096];
        long total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            total += read;
            if (total > 50_000_000) throw new InvalidDataException("CLI diagnostic output exceeded the allowed size.");
            tail.Append(buffer, 0, read);
            if (tail.Length > tailCharacters) tail.Remove(0, tail.Length - tailCharacters);
        }
        return tail.ToString();
    }
}
