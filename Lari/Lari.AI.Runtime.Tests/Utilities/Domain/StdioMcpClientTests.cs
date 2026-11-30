using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.Mcp;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

[Collection(ProcessWideStateCollection.Name)]
public sealed class StdioMcpClientTests
{
    private const string ArgumentSecret = "SUPER-SECRET-ARG-7f3a";

    [Fact]
    public async Task InitializeAsync_RequestPendingWhenProcessExits_FailsPromptly()
    {
        // The process reads the initialize request and exits without answering it.
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/c \"set /p line= & exit /b 3\"")
            : ("/bin/sh", "-c \"read line; exit 3\"");
        using var client = new StdioMcpClient(command, arguments, serverName: "exits-early");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(() => client.InitializeAsync(cts.Token));

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"The pending request took {stopwatch.Elapsed} to fail after the process exited.");
    }

    [Fact]
    public async Task ProcessExit_LogsServerNameAndNeverTheArgumentSecret()
    {
        var logger = new CapturingLogger();
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", $"/c \"echo server-warning 1>&2 & exit /b 0 & rem {ArgumentSecret}\"")
            : ("/bin/sh", $"-c \"echo server-warning >&2; exit 0 # {ArgumentSecret}\"");
        using var client = new StdioMcpClient(
            command,
            arguments,
            serverName: "secret-server",
            logger: logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAnyAsync<Exception>(() => client.InitializeAsync(cts.Token));

        var messages = logger.Snapshot();
        Assert.Contains(messages, message => message.Contains("secret-server", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains(ArgumentSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChildProcess_DoesNotSeeHostVariables()
    {
        const string name = "LARI_TEST_SENTINEL";
        Environment.SetEnvironmentVariable(name, "leak-7f3a");
        try
        {
            var logger = new CapturingLogger();
            var (command, arguments) = EchoToStderr(name);
            using var client = new StdioMcpClient(command, arguments, serverName: "env-server", logger: logger);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            await Assert.ThrowsAnyAsync<Exception>(() => client.InitializeAsync(cts.Token));

            // The child printed its view of the variable; wait for that line before asserting on it.
            Assert.True(await WaitForStderrAsync(logger), "The child's stderr line was not logged.");
            Assert.Contains(logger.Snapshot(), message => message.Contains("seen=", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Snapshot(), message => message.Contains("leak-7f3a", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task ChildProcess_SeesTheVariablesItWasConfiguredWith()
    {
        var logger = new CapturingLogger();
        var (command, arguments) = EchoToStderr("LARI_TEST_CONFIGURED");
        using var client = new StdioMcpClient(
            command,
            arguments,
            environmentVariables: new Dictionary<string, string> { ["LARI_TEST_CONFIGURED"] = "configured-9c1e" },
            serverName: "env-server",
            logger: logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAnyAsync<Exception>(() => client.InitializeAsync(cts.Token));

        Assert.True(await WaitForStderrAsync(logger), "The child's stderr line was not logged.");
        Assert.Contains(logger.Snapshot(), message => message.Contains("configured-9c1e", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallToolAsync_BeforeInitialize_FailsImmediately()
    {
        using var client = new StdioMcpClient("unused");

        var call = client.CallToolAsync("tool", null, CancellationToken.None);
        var finished = await Task.WhenAny(call, Task.Delay(2000, TestContext.Current.CancellationToken));

        Assert.Same(call, finished);
        await Assert.ThrowsAsync<InvalidOperationException>(() => call);
    }

    [Fact]
    public async Task Request_WhenTheServerNeverReadsStdin_IsCancelledWithinTwoSeconds()
    {
        using var server = FakeMcpServer.AnsweringInitializeThenSleeping();
        using var client = new StdioMcpClient(server.Command, server.Arguments, serverName: "stuck");
        using var init = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await client.InitializeAsync(init.Token);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var stopwatch = Stopwatch.StartNew();

        // 4 MB is far more than a pipe holds, so the write itself blocks.
        var call = client.CallToolAsync("tool", JsonValue.Create(new string('x', 4_000_000)), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"The cancelled call took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task CallToolAsync_ReadsIsErrorFromTheServer()
    {
        using var server = FakeMcpServer.Responding("""{"content":[{"type":"text","text":"boom"}],"isError":true,"structuredContent":{"n":1}}""");
        using var client = new StdioMcpClient(server.Command, server.Arguments, serverName: "reports-errors");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await client.InitializeAsync(cts.Token);

        var result = await client.CallToolAsync("tool", null, cts.Token);

        Assert.True(result.IsError);
        Assert.Equal("boom", result.Content![0]!["text"]!.GetValue<string>());
        Assert.Equal(1, result.StructuredContent!["n"]!.GetValue<int>());
    }

    [Fact]
    public async Task ALineLongerThanTheCap_TerminatesTheClientWithAClearError()
    {
        using var server = FakeMcpServer.AnsweringInitializeThenWritingALongLine(9 * 1024 * 1024);
        using var client = new StdioMcpClient(server.Command, server.Arguments, serverName: "long-line");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await client.InitializeAsync(cts.Token);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => client.CallToolAsync("tool", null, cts.Token));

        Assert.Contains("exceeded", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANormalClose_WithoutALogger_WritesNothingToStandardError()
    {
        var serverName = $"quiet-{Guid.NewGuid():N}";
        var captured = new StringWriter();
        var original = Console.Error;
        Console.SetError(TextWriter.Synchronized(captured));
        try
        {
            using var server = FakeMcpServer.Responding("""{"content":[],"isError":false}""");
            Task? listener;
            using (var client = new StdioMcpClient(server.Command, server.Arguments, serverName: serverName))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await client.InitializeAsync(cts.Token);
                listener = client.OutputListenerTask;
            }

            Assert.NotNull(listener);
            await listener.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
        finally
        {
            Console.SetError(original);
        }

        Assert.DoesNotContain(serverName, captured.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatExitsOnItsOwn_IsStillReportedToTheLogger()
    {
        var logger = new CapturingLogger();
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/c \"exit /b 0\"")
            : ("/bin/sh", "-c \"exit 0\"");
        using var client = new StdioMcpClient(command, arguments, serverName: "vanishing", logger: logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAnyAsync<Exception>(() => client.InitializeAsync(cts.Token));

        Assert.Contains(logger.Snapshot(), message => message.Contains("closed its output stream", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParallelCalls_WriteWholeLines()
    {
        using var server = FakeMcpServer.Responding("""{"content":[],"isError":false}""");
        using var client = new StdioMcpClient(server.Command, server.Arguments, serverName: "parallel");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await client.InitializeAsync(cts.Token);
        var argument = JsonValue.Create(new string('y', 50_000));

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => client.CallToolAsync("tool", argument, cts.Token), cts.Token)));

        Assert.All(results, result => Assert.False(result.IsError));
    }

    // The prefix keeps the line non-empty: the client does not log empty stderr lines, and a POSIX shell prints one for an unset variable.
    private static (string Command, string Arguments) EchoToStderr(string variable)
        => OperatingSystem.IsWindows()
            ? ("cmd.exe", $"/c \"echo seen=%{variable}% 1>&2\"")
            : ("/bin/sh", $"-c \"echo seen=${variable} >&2\"");

    private static async Task<bool> WaitForStderrAsync(CapturingLogger logger)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (logger.Snapshot().Any(message => message.Contains("wrote to stderr", StringComparison.Ordinal)))
            {
                return true;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return false;
    }

    private sealed class CapturingLogger : ILogger<StdioMcpClient>
    {
        private readonly List<string> _messages = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception));
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_messages)
            {
                return _messages.ToArray();
            }
        }
    }
}
