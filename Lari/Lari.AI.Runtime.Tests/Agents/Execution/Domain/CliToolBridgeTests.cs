using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliToolBridgeTests
{
    private static readonly ToolDescriptor Lookup = new("lookup", "Looks things up",
        [new ToolParameterDescriptor("query", "What to find", "String", true), new ToolParameterDescriptor("limit", null, "Int32", false)]);

    private sealed class FakeGateway(params ToolDescriptor[] tools) : IAgentToolGateway
    {
        public List<(string Name, string Arguments)> Calls { get; } = [];
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(tools);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
        {
            Calls.Add((toolName, argumentsJson));
            return ValueTask.FromResult(new AgentToolCallOutcome("c1", toolName, toolName == "boom" ? "failed" : "result for " + argumentsJson, toolName == "boom"));
        }
    }

    private static async Task<(HttpStatusCode Status, JsonElement? Body)> Post(CliToolBridge bridge, object? payload, string? token, string path = "/mcp")
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(bridge.Endpoint, path))
        {
            Content = JsonContent.Create(payload)
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length == 0 ? null : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task RequiresTheAttemptTokenAndOnlyServesTheMcpPath()
    {
        var gateway = new FakeGateway(Lookup);
        await using var bridge = (await CliToolBridge.TryStartAsync(gateway, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))!;
        var list = new { jsonrpc = "2.0", id = 1, method = "tools/list" };

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(bridge, list, null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(bridge, list, "wrong")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(bridge, list, bridge.Token, "/other")).Status);
        Assert.Empty(gateway.Calls);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var get = new HttpRequestMessage(HttpMethod.Get, bridge.Endpoint);
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bridge.Token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.SendAsync(get, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task SpeaksInitializeListAndCall()
    {
        var gateway = new FakeGateway(Lookup, new ToolDescriptor("bad name!", "sent under a safe name", []));
        await using var bridge = (await CliToolBridge.TryStartAsync(gateway, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))!;

        var init = (await Post(bridge, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-03-26" } }, bridge.Token)).Body!.Value;
        Assert.Equal("2025-03-26", init.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.True(init.GetProperty("result").GetProperty("capabilities").TryGetProperty("tools", out _));

        var notification = await Post(bridge, new { jsonrpc = "2.0", method = "notifications/initialized" }, bridge.Token);
        Assert.Equal(HttpStatusCode.Accepted, notification.Status);

        var list = (await Post(bridge, new { jsonrpc = "2.0", id = 2, method = "tools/list" }, bridge.Token)).Body!.Value;
        var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(["lookup", "bad_name_"], tools.Select(entry => entry.GetProperty("name").GetString()));
        var tool = tools[0];
        Assert.Equal("lookup", tool.GetProperty("name").GetString());
        var schema = tool.GetProperty("inputSchema");
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("limit").GetProperty("type").GetString());
        Assert.Equal("query", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());

        var call = (await Post(bridge, new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "lookup", arguments = new { query = "x" } } }, bridge.Token)).Body!.Value;
        var result = call.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Contains("\"query\":\"x\"", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("lookup", Assert.Single(gateway.Calls).Name);

        var unknown = (await Post(bridge, new { jsonrpc = "2.0", id = 4, method = "resources/list" }, bridge.Token)).Body!.Value;
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task ToolFailureComesBackAsStructuredError()
    {
        await using var bridge = (await CliToolBridge.TryStartAsync(new FakeGateway(new ToolDescriptor("boom", "x", [])), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))!;
        var call = (await Post(bridge, new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "boom" } }, bridge.Token)).Body!.Value;
        Assert.True(call.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    /// <summary>A gateway whose call signals that it started and then waits until the test lets it finish.</summary>
    private sealed class FailingGateway(Exception failure, params ToolDescriptor[] tools) : IAgentToolGateway
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(tools);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
            => throw failure;
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<(string Message, Exception? Error)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((formatter(state, exception), exception));
        }
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task AToolThatThrowsIsAnsweredWithItsRequestIdAndLoggedWithTheRun(Type type)
    {
        var failure = (Exception)Activator.CreateInstance(type, "secret detail")!;
        var logger = new ListLogger();
        await using var bridge = (await CliToolBridge.TryStartAsync(new FailingGateway(failure, Lookup), TimeSpan.FromMinutes(1),
            logger, "run-42", TestContext.Current.CancellationToken))!;

        var (status, body) = await Post(bridge, new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = "lookup" } }, bridge.Token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(7, body!.Value.GetProperty("id").GetInt32());
        Assert.Equal(-32603, body.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain("secret detail", body.Value.GetRawText());
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("run-42", entry.Message);
        Assert.Contains("lookup", entry.Message);
        Assert.Same(failure, entry.Error);
    }

    private sealed class GatedGateway(params ToolDescriptor[] tools) : IAgentToolGateway
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(tools);
        public async ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Gate.Task;
            return new AgentToolCallOutcome("c1", toolName, "finished", false);
        }
    }

    private static readonly object CallLookup = new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "lookup" } };

    private sealed class ThrowingGateway(params ToolDescriptor[] tools) : IAgentToolGateway
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(tools);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("secret detail");
    }

    [Fact]
    public async Task AMalformedRequestAndAThrowingToolAreAnsweredWithJsonRpcErrors()
    {
        await using var bridge = (await CliToolBridge.TryStartAsync(new ThrowingGateway(Lookup), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))!;

        var numericMethod = await Post(bridge, new { jsonrpc = "2.0", id = 1, method = 5 }, bridge.Token);
        Assert.Equal(HttpStatusCode.OK, numericMethod.Status);
        Assert.Equal(-32600, numericMethod.Body!.Value.GetProperty("error").GetProperty("code").GetInt32());

        var throwing = await Post(bridge, CallLookup, bridge.Token);
        Assert.Equal(HttpStatusCode.OK, throwing.Status);
        var error = throwing.Body!.Value.GetProperty("error");
        Assert.Equal(-32603, error.GetProperty("code").GetInt32());
        Assert.DoesNotContain("secret detail", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ACallInFlightWhenTheBridgeIsDisposedStillCompletes()
    {
        var token = TestContext.Current.CancellationToken;
        var gateway = new GatedGateway(Lookup);
        var bridge = (await CliToolBridge.TryStartAsync(gateway, TimeSpan.FromMinutes(1), token))!;
        var call = Post(bridge, CallLookup, bridge.Token);
        await gateway.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), token);

        var disposing = bridge.DisposeAsync().AsTask();
        gateway.Gate.SetResult();
        var (status, body) = await call.WaitAsync(TimeSpan.FromSeconds(60), token);
        await disposing.WaitAsync(TimeSpan.FromSeconds(60), token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("finished", body!.Value.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task DisposeDoesNotWaitLongerThanTheGraceForAStuckCall()
    {
        var token = TestContext.Current.CancellationToken;
        var gateway = new GatedGateway(Lookup);
        var bridge = (await CliToolBridge.TryStartAsync(gateway, TimeSpan.FromMinutes(1), token))!;
        var call = Post(bridge, CallLookup, bridge.Token);
        await gateway.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), token);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        // The call never finishes, so a bridge that waited for it would hang until this bound; the grace (5 s) ends it long
        // before. The bound is generous because a loaded machine can delay the end of the grace by seconds.
        await bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60), token);

        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(4), "The bridge should have waited for the grace period.");
        gateway.Gate.SetResult();
        try { await call.WaitAsync(TimeSpan.FromSeconds(60), token); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException) { }
    }

    [Fact]
    public async Task AnUnauthenticatedRequestIsRejectedBeforeItsBodyIsRead()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = (await CliToolBridge.TryStartAsync(new FakeGateway(Lookup), TimeSpan.FromMinutes(1), token))!;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(bridge.Endpoint.Host, bridge.Endpoint.Port, token);
        var stream = client.GetStream();
        var head = "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer wrong\r\nContent-Type: application/json\r\nContent-Length: 1000000\r\n\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head), token);

        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer, token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), token);

        Assert.StartsWith("HTTP/1.1 401", System.Text.Encoding.ASCII.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task TheSeventeenthConcurrentConnectionIsClosed()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = (await CliToolBridge.TryStartAsync(new FakeGateway(Lookup), TimeSpan.FromMinutes(1), token))!;
        var idle = new List<System.Net.Sockets.TcpClient>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var client = new System.Net.Sockets.TcpClient();
                idle.Add(client);
                await client.ConnectAsync(bridge.Endpoint.Host, bridge.Endpoint.Port, token);
            }

            using var extra = new System.Net.Sockets.TcpClient();
            await extra.ConnectAsync(bridge.Endpoint.Host, bridge.Endpoint.Port, token);
            var read = 1;
            try { read = await extra.GetStream().ReadAsync(new byte[16], token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), token); }
            catch (IOException) { read = 0; }
            Assert.Equal(0, read);
        }
        finally
        {
            foreach (var client in idle) client.Dispose();
        }

        // The slots come back once the idle connections are gone.
        var recovered = false;
        for (var attempt = 0; attempt < 50 && !recovered; attempt++)
        {
            try
            {
                recovered = (await Post(bridge, new { jsonrpc = "2.0", id = 1, method = "ping" }, bridge.Token)).Status == HttpStatusCode.OK;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100, token);
            }
        }
        Assert.True(recovered);
    }

    [Fact]
    public async Task NoEligibleToolsMeansNoListener()
    {
        Assert.Null(await CliToolBridge.TryStartAsync(null, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken));
        Assert.Null(await CliToolBridge.TryStartAsync(new FakeGateway(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopsListeningWhenDisposed()
    {
        var bridge = (await CliToolBridge.TryStartAsync(new FakeGateway(Lookup), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))!;
        var endpoint = bridge.Endpoint;
        var token = bridge.Token;
        await bridge.DisposeAsync();

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Ports are handed out by the system, and another test's listener may have taken this one a moment after the bridge
        // released it. The bridge is gone when the connection is refused, or when whatever answers is not the bridge: it
        // would have accepted this token.
        try
        {
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
        catch (HttpRequestException)
        {
        }
    }

    // --- runtime gateway ---

    private sealed class RecordingInvoker : IToolInvoker
    {
        public List<string> Invoked { get; } = [];
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Invoked.Add(context.ToolName);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ran " + context.ToolName));
        }
    }

    private sealed class CallingBackend(Func<IAgentToolGateway, Task> script) : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await script(context.ToolGateway!);
            yield return "done";
        }
    }

    [Fact]
    public async Task RuntimeGatewayOffersOnlyReadOnlyToolsAndPublishesOneTransitionPerCall()
    {
        var token = TestContext.Current.CancellationToken;
        var read = new ToolDescriptor("read_thing", "reads", []);
        var write = new ToolDescriptor("write_thing", "writes", []) { Risk = ToolRisk.Write };
        var approval = new ToolDescriptor("approved_thing", "needs approval", []) { RequiresApproval = true };
        var privileged = new ToolDescriptor("admin_thing", "privileged", []) { Risk = ToolRisk.Privileged };
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [read, write, approval, privileged]
        };
        registry.Register(agent);
        var invoker = new RecordingInvoker();
        IReadOnlyList<string>? offered = null;
        AgentToolCallOutcome? allowed = null, blocked = null, unknown = null;
        var backend = new CallingBackend(async gateway =>
        {
            offered = (await gateway.ListAsync(token)).Select(t => t.Name).ToList();
            allowed = await gateway.CallAsync("read_thing", "{}", token);
            blocked = await gateway.CallAsync("admin_thing", "{}", token);
            unknown = await gateway.CallAsync("nope", "{}", token);
        });
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: invoker, executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t", UserId = "u" }, token)
            .ToListAsync(cancellationToken: token);

        Assert.Equal(["read_thing"], offered);
        Assert.False(allowed!.IsError);
        Assert.True(blocked!.IsError);
        Assert.True(unknown!.IsError);
        Assert.Equal(["read_thing"], invoker.Invoked);
        Assert.Equal(3, events.Count(e => e.Type == AgentRunEventType.ToolCallRequested));
        Assert.Equal(3, events.Count(e => e.Type == AgentRunEventType.ToolCallCompleted));
        // Each requested event carries the id and name of its call (never the arguments), so a consumer pairs it with the completed one.
        string IdOf(AgentRunEvent e) => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(System.Text.Json.JsonSerializer.Serialize(e.Data)).GetProperty("toolCallId").GetString()!;
        Assert.Equal(
            events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted).Select(IdOf).Order(),
            events.Where(e => e.Type == AgentRunEventType.ToolCallRequested).Select(IdOf).Order());
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task WorkspaceOperationsProduceToolEventsAndCountAgainstTheLimit()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        // An agent without tools of its own: the workspace operations are the only thing the CLI can call.
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var workspace = Path.Combine(Path.GetTempPath(), "lari-ws-events-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var outcomes = new List<AgentToolCallOutcome>();
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync("t", "u", permissions: [LariPermissions.ToolsExecute], cancellationToken: token);
        try
        {
            var backend = new CallingBackend(async gateway =>
            {
                var workspaceGateway = new CliWorkspaceToolGateway(
                    gateway, workspace, new CliWorkspaceOptions { Enabled = true }, null, "t", "u1", "s1", "profile-1\n1");
                for (var i = 0; i < 2; i++) outcomes.Add(await workspaceGateway.CallAsync("workspace_list_dir", "{}", token));
            });
            var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
                runStore: new InMemoryRunStore(), runtimeLimits: RuntimeLimits.Default with { MaxToolCalls = 1 },
                authorizationService: new DefaultAuthorizationService(access.Resolver), executionBackends: [backend]);

            var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t", UserId = "u" }, token)
                .ToListAsync(cancellationToken: token);

            Assert.Equal([false, true], outcomes.Select(o => o.IsError));
            Assert.Contains("tool call limit", outcomes[1].Text);
            var requested = events.Where(e => e.Type == AgentRunEventType.ToolCallRequested).ToList();
            var completed = events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted).ToList();
            Assert.Equal(2, requested.Count);
            Assert.Equal(2, completed.Count);
            var first = JsonSerializer.Serialize(completed[0].Data);
            var second = JsonSerializer.Serialize(completed[1].Data);
            Assert.Contains("\"toolName\":\"workspace_list_dir\"", first);
            Assert.Contains("\"isError\":false", first);
            Assert.Contains("list .", first);
            Assert.Contains("\"isError\":true", second);
            Assert.Contains("tool call limit", second);
        }
        finally
        {
            Directory.Delete(workspace, true);
        }
    }

    [Fact]
    public async Task RuntimeGatewayEnforcesTheRunsToolCallLimit()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [new ToolDescriptor("read_thing", "reads", [])]
        };
        registry.Register(agent);
        var invoker = new RecordingInvoker();
        var outcomes = new List<AgentToolCallOutcome>();
        var backend = new CallingBackend(async gateway =>
        {
            for (var i = 0; i < 3; i++) outcomes.Add(await gateway.CallAsync("read_thing", "{}", token));
        });
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: invoker, runtimeLimits: RuntimeLimits.Default with { MaxToolCalls = 2 },
            executionBackends: [backend]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t" }, token).ToListAsync(cancellationToken: token);

        Assert.Equal([false, false, true], outcomes.Select(o => o.IsError));
        Assert.Equal(2, invoker.Invoked.Count);
    }

    private sealed class BigResultInvoker(string response) : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, response));
    }

    private static async Task<(AgentToolCallOutcome Outcome, string? EventResult)> CallThroughTheBridgeAsync(string response)
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [new ToolDescriptor("read_thing", "reads", [])]
        };
        registry.Register(agent);
        AgentToolCallOutcome? outcome = null;
        var backend = new CallingBackend(async gateway => outcome = await gateway.CallAsync("read_thing", "{}", token));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: new BigResultInvoker(response), executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t", UserId = "u" }, token)
            .ToListAsync(cancellationToken: token);

        var completed = events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(completed.Data);
        return (outcome!, data.GetProperty("result").GetString());
    }

    [Fact]
    public async Task RuntimeGatewayBoundsALargeToolResult()
    {
        var (outcome, eventResult) = await CallThroughTheBridgeAsync(new string('x', 5_000_000));

        Assert.False(outcome.IsError);
        Assert.True(outcome.Text.Length < 20_000, $"The bridged result had {outcome.Text.Length} characters.");
        Assert.Equal(outcome.Text, eventResult);
    }

    [Fact]
    public async Task RuntimeGatewayBoundsAResultWithManyLines()
    {
        var (outcome, _) = await CallThroughTheBridgeAsync(string.Join(Environment.NewLine, Enumerable.Range(1, 300).Select(i => $"line {i}")));

        Assert.False(outcome.IsError);
        Assert.Contains("exceeded 200 lines", outcome.Text, StringComparison.Ordinal);
    }

    private sealed class ThrowingInvoker : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("secret detail");
    }

    [Fact]
    public async Task RuntimeGatewayHidesToolFailureDetail()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [new ToolDescriptor("lookup", "looks up", [])]
        };
        registry.Register(agent);
        AgentToolCallOutcome? outcome = null;
        var backend = new CallingBackend(async gateway => outcome = await gateway.CallAsync("lookup", "{}", token));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: new ThrowingInvoker(), executionBackends: [backend]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t" }, token).ToListAsync(cancellationToken: token);

        Assert.True(outcome!.IsError);
        Assert.Equal("Tool 'lookup' failed.", outcome.Text);
    }

    [Fact]
    public async Task RuntimeGatewayRefusesAToolOutsideTheEligibleList()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [new ToolDescriptor("write_thing", "writes", []) { Risk = ToolRisk.Write }]
        };
        registry.Register(agent);
        var invoker = new RecordingInvoker();
        AgentToolCallOutcome? outcome = null;
        var backend = new CallingBackend(async gateway => outcome = await gateway.CallAsync("write_thing", "{}", token));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: invoker, executionBackends: [backend]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t" }, token).ToListAsync(cancellationToken: token);

        Assert.True(outcome!.IsError);
        Assert.Equal("Tool 'write_thing' is not available for this run.", outcome.Text);
        Assert.Empty(invoker.Invoked);
    }

    [Fact]
    public async Task RuntimeGatewayRejectsAMissingRequiredParameter()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            Tools = [Lookup]
        };
        registry.Register(agent);
        var invoker = new RecordingInvoker();
        AgentToolCallOutcome? outcome = null;
        var backend = new CallingBackend(async gateway => outcome = await gateway.CallAsync("lookup", "{}", token));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), toolInvoker: invoker, executionBackends: [backend]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t" }, token).ToListAsync(cancellationToken: token);

        Assert.True(outcome!.IsError);
        Assert.Equal("Schema validation failed: missing required parameter(s) query.", outcome.Text);
        Assert.Empty(invoker.Invoked);
    }
}
