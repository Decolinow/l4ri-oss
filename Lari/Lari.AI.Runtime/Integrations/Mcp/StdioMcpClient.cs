using Lari.AI.Core.Integrations.Mcp;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// An MCP client that starts the server as a local process and talks to it over standard input and output.
/// </summary>
public sealed class StdioMcpClient : IMcpClient
{
    private readonly string _command;
    private readonly string _arguments;
    private readonly string? _workingDirectory;
    private readonly IReadOnlyDictionary<string, string>? _environmentVariables;
    private readonly string _serverName;
    private readonly ILogger<StdioMcpClient>? _logger;
    private readonly IReadOnlyCollection<string>? _inheritedVariables;
    private Process? _process;
    private Task? _outputListener;
    private Task? _errorListener;

    // Set when the client itself closes the server, so the end of the output stream that follows is not reported as a surprise.
    private bool _closing;

    /// <summary>Completes when the reader of the server's output has stopped; for tests.</summary>
    internal Task? OutputListenerTask => _outputListener;
    private int _requestId = 0;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pendingRequests = new();
    // Guards the terminal state: once the server's output stream closes, no request
    // can be registered and every pending request is failed exactly once.
    private readonly object _pendingLock = new();
    private bool _terminated;

    // Why the client ended, kept so a request made after that point reports the real reason (the first one wins).
    private string? _terminalMessage;
    private const string TerminatedMessage = "The MCP server process exited before responding.";

    // A server that never ends a line would otherwise grow the host's memory without limit.
    private const int MaxLineCharacters = 8 * 1024 * 1024;
    private static readonly TimeSpan ErrorDrainTimeout = TimeSpan.FromSeconds(2);

    // Parallel requests share one writer; without the gate their lines could interleave.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    // Characters read past the end of a line belong to the next one and are kept here between reads.
    private readonly char[] _readBuffer = new char[8192];
    private int _readOffset;
    private int _readCount;

    internal static string ResolvePackageVersion()
    {
        var assembly = typeof(StdioMcpClient).Assembly;
        var version = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(version))
            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        var buildMetadataStart = version.IndexOf('+');
        return buildMetadataStart < 0 ? version : version[..buildMetadataStart];
    }

    /// <summary>
    /// Creates the client. Only the variables in <paramref name="environmentVariables"/> and <paramref name="inheritedVariables"/> reach the process.
    /// </summary>
    public StdioMcpClient(
        string command,
        string arguments = "",
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        string? serverName = null,
        ILogger<StdioMcpClient>? logger = null,
        IReadOnlyCollection<string>? inheritedVariables = null)
    {
        _command = command;
        _arguments = arguments;
        _workingDirectory = workingDirectory;
        _environmentVariables = environmentVariables;
        _serverName = serverName ?? "stdio";
        _logger = logger;
        _inheritedVariables = inheritedVariables;
    }

    // Variables a child process needs to start and to find its tools and temporary files. Everything else in the
    // host's environment (keys, connection strings, tokens) stays with the host.
    private static IReadOnlyCollection<string> DefaultInherited { get; } = OperatingSystem.IsWindows()
        ? ["PATH", "HOME", "TMPDIR", "TEMP", "TMP", "LANG", "SystemRoot", "PATHEXT", "ComSpec", "USERPROFILE"]
        : ["PATH", "HOME", "TMPDIR", "TEMP", "TMP", "LANG"];

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(_command, _arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(_workingDirectory))
        {
            psi.WorkingDirectory = _workingDirectory;
        }

        // Start from an empty environment: the child receives only the allowlisted host variables and the
        // variables configured for this server.
        var inherited = new Dictionary<string, string>();
        foreach (var name in _inheritedVariables ?? DefaultInherited)
        {
            if (Environment.GetEnvironmentVariable(name) is { } inheritedValue)
            {
                inherited[name] = inheritedValue;
            }
        }

        psi.Environment.Clear();
        foreach (var (key, value) in inherited)
        {
            psi.Environment[key] = value;
        }

        if (_environmentVariables is not null)
        {
            foreach (var (key, value) in _environmentVariables)
            {
                psi.Environment[key] = value;
            }
        }

        _process = await Lari.AI.Runtime.Shared.Processes.ProcessStart.StartAsync(psi, cancellationToken).ConfigureAwait(false);

        _outputListener = Task.Run(ListenOutputAsync);
        _errorListener = Task.Run(ListenErrorAsync);

        try
        {
            await SendRequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "LARI-Client", ["version"] = ResolvePackageVersion() }
            }, cancellationToken);

            try
            {
                await SendNotificationAsync("notifications/initialized", new JsonObject());
            }
            catch (IOException) when (IsTerminated(out var terminalMessage))
            {
                // The server answered and then broke the protocol (for example a line beyond the cap) before this write; the
                // listener has already ended the client with the reason, which is a clearer error than a broken pipe.
                throw new InvalidOperationException(terminalMessage);
            }
        }
        catch
        {
            // A client that failed to start must not leave its process running, even if the caller forgets to dispose it.
            Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task PingAsync(CancellationToken cancellationToken = default)
        => await SendRequestAsync("ping", new JsonObject(), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("tools/list", new JsonObject(), cancellationToken);
        var tools = response?["tools"]?.AsArray();
        var result = new List<McpTool>();
        if (tools != null)
        {
            foreach (var t in tools)
            {
                result.Add(new McpTool(
                    t!["name"]!.ToString(),
                    t["description"]?.ToString(),
                    t["inputSchema"]?.DeepClone()
                ));
            }
        }
        return result;
    }

    /// <inheritdoc />
    public async Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = arguments?.DeepClone()
        }, cancellationToken);

        // Only a JSON true counts as an error; anything else (absent, a string, a number) is a success.
        var isError = response?["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        return new McpToolCallResult(response?["content"], isError, response?["structuredContent"]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("resources/list", new JsonObject(), cancellationToken);
        var resources = response?["resources"]?.AsArray();
        var result = new List<McpResource>();
        if (resources != null)
        {
            foreach (var r in resources)
            {
                result.Add(new McpResource(
                    r!["uri"]!.ToString(),
                    r["name"]!.ToString(),
                    r["description"]?.ToString(),
                    r["mimeType"]?.ToString()
                ));
            }
        }
        return result;
    }

    /// <inheritdoc />
    public async Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("resources/read", new JsonObject { ["uri"] = uri }, cancellationToken);
        return response?["contents"]?.ToString() ?? string.Empty;
    }

    private async Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken cancellationToken)
    {
        if (_process is null && method != "initialize")
        {
            throw new InvalidOperationException("The MCP client is not initialized.");
        }

        var id = Interlocked.Increment(ref _requestId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            if (_terminated)
            {
                throw new InvalidOperationException(_terminalMessage ?? TerminatedMessage);
            }

            _pendingRequests[id] = tcs;
        }

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params
        };

        // Registered before the write: a server that stops reading its input would otherwise block the write, and with
        // it the caller, for good.
        using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        try
        {
            var write = WriteLineAsync(request.ToJsonString(), cancellationToken);
            if (await Task.WhenAny(write, tcs.Task).ConfigureAwait(false) == write)
            {
                try
                {
                    await write.ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The server closed its input. The pending request is failed when its
                    // output stream closes, so the caller gets the same error either way.
                }
                catch (OperationCanceledException)
                {
                    AbandonAfterInterruptedWrite();
                    throw;
                }
            }
            else
            {
                // The request ended (cancelled, or failed by the process exiting) while the line was still being
                // written. Part of a line may be in the pipe, so the client is not usable any more.
                AbandonAfterInterruptedWrite();
                _ = write.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    private bool IsTerminated(out string message)
    {
        lock (_pendingLock)
        {
            message = _terminalMessage ?? TerminatedMessage;
            return _terminated;
        }
    }

    private void AbandonAfterInterruptedWrite()
        => FailPendingRequests("The MCP request was cancelled while being written.");

    private async Task SendNotificationAsync(string method, JsonObject @params)
    {
        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params
        };

        await WriteLineAsync(notification.ToJsonString());
    }

    private async Task WriteLineAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_process?.StandardInput is { } stdin)
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stdin.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
                await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
    }

    private async Task ListenOutputAsync()
    {
        try
        {
            while (_process is not null)
            {
                var line = await ReadBoundedLineAsync(_process.StandardOutput);
                if (line is null)
                {
                    // End of stream: the server exited or closed its output.
                    break;
                }

                if (string.IsNullOrEmpty(line)) continue;

                try
                {
                    var node = JsonNode.Parse(line);
                    if (node?["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id))
                    {
                        if (_pendingRequests.TryRemove(id, out var tcs))
                        {
                            if (node["error"] != null)
                            {
                                tcs.TrySetException(new Exception(node["error"]!["message"]?.ToString()));
                            }
                            else
                            {
                                tcs.TrySetResult(node["result"]?.DeepClone());
                            }
                        }
                    }
                }
                catch { /* Ignore invalid JSON or notifications for now */ }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe broke; treated the same as end of stream below.
        }
        catch (InvalidDataException exception)
        {
            // The server wrote a line beyond the cap: fail what is waiting with the reason and stop the server.
            Report(exception.Message);
            FailPendingRequests(exception.Message);
            KillProcess();
            return;
        }
        finally
        {
            // A server that fails on start-up usually says why on its standard error just before it exits. The caller learns
            // of the failure from the pending request below and then disposes the client, which closes that stream; without
            // this wait the explanation could still be unread. It is bounded, because a server that closed only its output
            // keeps the error stream open.
            if (!Volatile.Read(ref _closing) && _errorListener is { } errorListener)
            {
                await Task.WhenAny(errorListener, Task.Delay(ErrorDrainTimeout)).ConfigureAwait(false);
            }

            // Log before failing requests, so a caller that observes the failure also
            // observes the diagnostic line.
            // A close that the client asked for (Dispose) is expected and is not worth a line on the host's stderr.
            if (Volatile.Read(ref _closing))
            {
                _logger?.LogDebug("MCP server '{ServerName}' closed its output stream after the client closed it.", _serverName);
            }
            else
            {
                Report($"MCP server '{_serverName}' closed its output stream.");
            }

            FailPendingRequests(TerminatedMessage);
        }
    }

    private async Task<string?> ReadBoundedLineAsync(StreamReader reader)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (_readOffset == _readCount)
            {
                _readCount = await reader.ReadAsync(_readBuffer.AsMemory()).ConfigureAwait(false);
                _readOffset = 0;
                if (_readCount == 0)
                {
                    // End of stream; a last line without a line break is still a line.
                    return line.Length == 0 ? null : line.ToString();
                }
            }

            var span = _readBuffer.AsSpan(_readOffset, _readCount - _readOffset);
            var newline = span.IndexOf('\n');
            var take = newline < 0 ? span.Length : newline;
            if (line.Length + take > MaxLineCharacters)
            {
                throw new InvalidDataException(
                    $"MCP server '{_serverName}' sent a line that exceeded {MaxLineCharacters} characters.");
            }

            line.Append(span[..take]);
            if (newline >= 0)
            {
                _readOffset += newline + 1;
                return line.Length > 0 && line[^1] == '\r' ? line.ToString(0, line.Length - 1) : line.ToString();
            }

            _readOffset = _readCount;
        }
    }

    private void KillProcess()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    private async Task ListenErrorAsync()
    {
        try
        {
            while (_process is not null)
            {
                var line = await _process.StandardError.ReadLineAsync();
                if (line is null)
                {
                    break;
                }

                if (!string.IsNullOrEmpty(line))
                {
                    Report($"MCP server '{_serverName}' wrote to stderr: {line}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Stderr is diagnostic only; a broken pipe is not an error for the caller.
        }
    }

    private void FailPendingRequests(string reason)
    {
        lock (_pendingLock)
        {
            _terminated = true;
            _terminalMessage ??= reason;
            foreach (var id in _pendingRequests.Keys)
            {
                if (_pendingRequests.TryRemove(id, out var tcs))
                {
                    tcs.TrySetException(new InvalidOperationException(reason));
                }
            }
        }
    }

    private void Report(string message)
    {
        if (_logger is not null)
        {
            _logger.LogWarning("{Message}", message);
        }
        else
        {
            Console.Error.WriteLine($"MCP [{_serverName}]: {message}");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Volatile.Write(ref _closing, true);
        _writeGate.Dispose();
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the status check and cleanup.
        }
        finally
        {
            _process?.Dispose();
        }
    }
}
