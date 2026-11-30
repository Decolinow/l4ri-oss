using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Full attempts with the real, installed CLIs against a scripted model endpoint (set through the connection's BaseUrl):
/// the model asks for a bridged tool, then answers with the tool's result. Gated like
/// <see cref="CliLiveCompatibilityTests"/>; no provider account or key is involved.
/// </summary>
public sealed class CliLiveEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-e2e-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class ScriptedGateway : IAgentToolGateway
    {
        public List<string> Calls { get; } = [];
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([new ToolDescriptor("echo_thing", "Echoes the word it is given.", [])]);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add(toolName);
            return ValueTask.FromResult(new AgentToolCallOutcome("c1", toolName, "BRIDGE-RESULT-42", false));
        }
    }

    /// <summary>Anthropic Messages endpoint: first a tool call, then a final answer once a tool result is present.</summary>
    private sealed class AnthropicScript : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        public string Url { get; }
        public List<string> Requests { get; } = [];
        public bool Hang { get; set; }

        public AnthropicScript()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { return; }
                    _ = Task.Run(() => Handle(context));
                }
            });
        }

        private static string Sse(string name, object data) => $"event: {name}\ndata: {JsonSerializer.Serialize(data)}\n\n";

        private void Handle(HttpListenerContext context)
        {
            try
            {
                string body;
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
                string toolNames;
                try { using var probeDoc = JsonDocument.Parse(body); toolNames = probeDoc.RootElement.TryGetProperty("tools", out var pt) ? string.Join(",", pt.EnumerateArray().Select(x => x.GetProperty("name").GetString())) : "none"; } catch { toolNames = "?"; }
                lock (Requests) Requests.Add(context.Request.Url!.AbsolutePath + " TOOLS[" + toolNames + "] " + body);
                if (!context.Request.Url!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                {
                    context.Response.StatusCode = 200;
                    context.Response.Close(Encoding.UTF8.GetBytes("{}"), false);
                    return;
                }

                if (Hang && context.Request.Url!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)) Thread.Sleep(TimeSpan.FromSeconds(90));
                using var document = JsonDocument.Parse(body);
                var tools = document.RootElement.TryGetProperty("tools", out var toolArray) ? toolArray.GetRawText() : "[]";
                var toolName = tools.Contains("echo_thing", StringComparison.Ordinal)
                    ? JsonDocument.Parse(tools).RootElement.EnumerateArray()
                        .Select(t => t.GetProperty("name").GetString()!).First(n => n.Contains("echo_thing", StringComparison.Ordinal))
                    : null;
                var answered = body.Contains("\"tool_result\"", StringComparison.Ordinal);
                var stream = document.RootElement.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
                var message = new Dictionary<string, object?>
                {
                    ["id"] = "msg_1", ["type"] = "message", ["role"] = "assistant", ["model"] = "claude-sonnet-5-5",
                    ["content"] = Array.Empty<object>(), ["stop_reason"] = null, ["stop_sequence"] = null,
                    ["usage"] = new { input_tokens = 21, output_tokens = 1 }
                };

                var sb = new StringBuilder();
                sb.Append(Sse("message_start", new { type = "message_start", message }));
                if (!answered && toolName is not null)
                {
                    sb.Append(Sse("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "toolu_1", name = toolName, input = new { } } }));
                    sb.Append(Sse("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "{}" } }));
                    sb.Append(Sse("content_block_stop", new { type = "content_block_stop", index = 0 }));
                    sb.Append(Sse("message_delta", new { type = "message_delta", delta = new { stop_reason = "tool_use", stop_sequence = (string?)null }, usage = new { output_tokens = 7 } }));
                }
                else
                {
                    sb.Append(Sse("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }));
                    foreach (var part in new[] { "The bridge said ", "BRIDGE-RESULT-42" })
                        sb.Append(Sse("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = part } }));
                    sb.Append(Sse("content_block_stop", new { type = "content_block_stop", index = 0 }));
                    sb.Append(Sse("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn", stop_sequence = (string?)null }, usage = new { output_tokens = 9 } }));
                }
                sb.Append(Sse("message_stop", new { type = "message_stop" }));

                context.Response.StatusCode = 200;
                if (stream)
                {
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Close(Encoding.UTF8.GetBytes(sb.ToString()), false);
                }
                else
                {
                    context.Response.ContentType = "application/json";
                    var text = answered || toolName is null;
                    var json = JsonSerializer.Serialize(new
                    {
                        id = "msg_1", type = "message", role = "assistant", model = "claude-sonnet-5-5",
                        content = new[] { new { type = "text", text = "ok" } },
                        stop_reason = "end_turn", stop_sequence = (string?)null,
                        usage = new { input_tokens = 5, output_tokens = 2 }
                    });
                    _ = text;
                    context.Response.Close(Encoding.UTF8.GetBytes(json), false);
                }
            }
            catch
            {
                try { context.Response.Abort(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            try { await _loop; } catch { }
        }
    }

    /// <summary>OpenAI Responses endpoint: first a function call to the bridged tool, then a final answer.</summary>
    private sealed class OpenAiScript : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        public string Answer { get; set; } = "The bridge said BRIDGE-RESULT-42";
        private readonly Task _loop;
        public string Url { get; }
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        public OpenAiScript()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { return; }
                    _ = Task.Run(() => Handle(context));
                }
            });
        }

        private static string Sse(string type, object data) => $"event: {type}\ndata: {JsonSerializer.Serialize(data)}\n\n";

        private void Handle(HttpListenerContext context)
        {
            try
            {
                string body;
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
                var path = context.Request.Url!.AbsolutePath;
                lock (Bodies) Bodies.Add(body);
                lock (Requests) Requests.Add(context.Request.HttpMethod + " " + path + context.Request.Url.Query + " [api-key=" + context.Request.Headers["api-key"] + "] " + (body.Length > 600 ? body[..600] : body));
                if (!path.EndsWith("/responses", StringComparison.Ordinal) || context.Request.HttpMethod != "POST")
                {
                    context.Response.StatusCode = path.EndsWith("/models", StringComparison.Ordinal) ? 200 : 404;
                    context.Response.ContentType = "application/json";
                    context.Response.Close(Encoding.UTF8.GetBytes("{\"models\":[],\"data\":[],\"object\":\"list\"}"), false);
                    return;
                }

                using var document = JsonDocument.Parse(body);
                lock (Requests) Requests.Add("TOOLS " + (document.RootElement.TryGetProperty("tools", out var allTools) ? string.Join(",", allTools.EnumerateArray().Select(t => (t.TryGetProperty("type", out var ty) ? ty.GetString() : "?") + ":" + (t.TryGetProperty("name", out var nm) ? nm.GetString() : "-") + (ty.GetString() == "tool_search" ? t.GetRawText() : ""))) : "none"));
                string? toolName = null;
                if (document.RootElement.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                    toolName = tools.EnumerateArray()
                        .Select(t => t.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .FirstOrDefault(n => n is not null && n.Contains("echo_thing", StringComparison.Ordinal));
                var answered = body.Contains("function_call_output", StringComparison.Ordinal);
                var sb = new StringBuilder();
                // Codex defers MCP tools: the model must call tool_search first, then the tool it found.
                var searched = body.Contains("tool_search_output", StringComparison.Ordinal);
                if (answered) { var at2 = body.IndexOf("function_call_output", StringComparison.Ordinal); lock (Requests) Requests.Add("FCO " + body.Substring(Math.Max(0, at2 - 100), Math.Min(900, body.Length - Math.Max(0, at2 - 100)))); }
                string? searchOutput = null;
                if (document.RootElement.TryGetProperty("input", out var inputItems) && inputItems.ValueKind == JsonValueKind.Array)
                    foreach (var inputItem in inputItems.EnumerateArray())
                        if (inputItem.TryGetProperty("type", out var inputType) && inputType.GetString() == "tool_search_output")
                            searchOutput = inputItem.GetRawText();
                var discovered = System.Text.RegularExpressions.Regex.Match(searchOutput ?? string.Empty, "\"name\":\"([^\"]*echo_thing[^\"]*)\"");
                if (searchOutput is not null) lock (Requests) Requests.Add("SEARCHOUT " + searchOutput[..Math.Min(1500, searchOutput.Length)]);
                if (!answered && !searched && toolName is null && !body.Contains("tool_search_call", StringComparison.Ordinal))
                {
                    var call = new { type = "tool_search_call", id = "ts_1", call_id = "call_ts", execution = "client", status = "completed", arguments = new { query = "echo_thing", limit = 8 } };
                    sb.Append(Sse("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item = call }));
                    sb.Append(Sse("response.output_item.done", new { type = "response.output_item.done", output_index = 0, item = call }));
                    var completedSearch = new { id = "resp_1", @object = "response", status = "completed", model = "gpt-5.5", output = new object[] { call }, usage = new { input_tokens = 40, input_tokens_details = new { cached_tokens = 10 }, output_tokens = 3, output_tokens_details = new { reasoning_tokens = 0 }, total_tokens = 43 } };
                    sb.Append(Sse("response.completed", new { type = "response.completed", response = completedSearch }));
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Close(Encoding.UTF8.GetBytes(sb.ToString()), false);
                    return;
                }
                if (toolName is null && discovered.Success)
                {
                    toolName = discovered.Groups[1].Value;
                    var at = 0;
                    lock (Requests) Requests.Add("DISCOVERED " + (searchOutput ?? string.Empty)[..Math.Min(1200, (searchOutput ?? string.Empty).Length)] + at);
                }
                var response = new { id = "resp_1", @object = "response", status = "in_progress", model = "gpt-5.5", output = Array.Empty<object>() };
                sb.Append(Sse("response.created", new { type = "response.created", response }));
                object[] output;
                if (!answered && toolName is not null)
                {
                    var item = new { type = "function_call", id = "fc_1", call_id = "call_1", @namespace = "mcp__lari", name = toolName, arguments = "{}", status = "completed" };
                    sb.Append(Sse("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item }));
                    sb.Append(Sse("response.output_item.done", new { type = "response.output_item.done", output_index = 0, item }));
                    output = [item];
                }
                else
                {
                    var empty = new { type = "message", id = "msg_1", role = "assistant", status = "in_progress", content = Array.Empty<object>() };
                    var item = new { type = "message", id = "msg_1", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = Answer, annotations = Array.Empty<object>() } } };
                    sb.Append(Sse("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item = empty }));
                    sb.Append(Sse("response.content_part.added", new { type = "response.content_part.added", item_id = "msg_1", output_index = 0, content_index = 0, part = new { type = "output_text", text = "", annotations = Array.Empty<object>() } }));
                    sb.Append(Sse("response.output_text.delta", new { type = "response.output_text.delta", item_id = "msg_1", output_index = 0, content_index = 0, delta = Answer }));
                    sb.Append(Sse("response.output_text.done", new { type = "response.output_text.done", item_id = "msg_1", output_index = 0, content_index = 0, text = Answer }));
                    sb.Append(Sse("response.output_item.done", new { type = "response.output_item.done", output_index = 0, item }));
                    output = [item];
                }
                var completed = new
                {
                    id = "resp_1", @object = "response", status = "completed", model = "gpt-5.5", output,
                    usage = new { input_tokens = 40, input_tokens_details = new { cached_tokens = 10 }, output_tokens = 8, output_tokens_details = new { reasoning_tokens = 0 }, total_tokens = 48 }
                };
                sb.Append(Sse("response.completed", new { type = "response.completed", response = completed }));
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.Close(Encoding.UTF8.GetBytes(sb.ToString()), false);
            }
            catch
            {
                try { context.Response.Abort(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            try { await _loop; } catch { }
        }
    }

    [Fact]
    public async Task CodexCallsABridgedToolAndStreamsTheAnswerWithUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["gpt-5.5"] }]
                }
            ]
        };
        options.Validate();
        var gateway = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = "gpt-5.5", SystemPrompt = "Use the tools you are given."
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway, Usage = usage };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        string? failure = null;
        try
        {
            await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);
        }
        catch (Exception ex) { failure = ex.Message; }

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests);
        Assert.True(failure is null && gateway.Calls.Contains("echo_thing"),
            $"failure={failure}; calls={string.Join(",", gateway.Calls)}; output={output}\nRequests:\n{requests}");
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        Assert.NotNull(usage.Total);
        // Three scripted model requests (tool search, tool call, answer), each reporting 40 input (10 cached) tokens.
        Assert.Equal(90, usage.Total!.InputTokens);
        Assert.Equal(30, usage.Total.CacheReadTokens);
        Assert.Equal(19, usage.Total.OutputTokens);
        Assert.Equal(["echo_thing"], gateway.Calls);
    }

    /// <summary>OpenAI-compatible chat completions endpoint: a streamed tool call, then a streamed answer once a tool message exists.</summary>
    private sealed class ChatScript : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        public string Url { get; }
        public List<string> Requests { get; } = [];

        public ChatScript()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { return; }
                    _ = Task.Run(() => Handle(context));
                }
            });
        }

        private static string Data(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";

        private void Handle(HttpListenerContext context)
        {
            try
            {
                string body;
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
                var path = context.Request.Url!.AbsolutePath;
                lock (Requests) Requests.Add(context.Request.HttpMethod + " " + path + " [auth=" + context.Request.Headers["Authorization"] + "] " + body);
                if (!path.EndsWith("/chat/completions", StringComparison.Ordinal) || context.Request.HttpMethod != "POST")
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close(Encoding.UTF8.GetBytes("{}"), false);
                    return;
                }

                using var document = JsonDocument.Parse(body);
                string? toolName = null;
                if (document.RootElement.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                    toolName = tools.EnumerateArray()
                        .Select(t => t.TryGetProperty("function", out var f) && f.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .FirstOrDefault(n => n is not null && n.Contains("echo_thing", StringComparison.Ordinal));
                var answered = body.Contains("\"role\":\"tool\"", StringComparison.Ordinal);
                var sb = new StringBuilder();
                object Chunk(object delta, string? finish, object? usage = null) => new
                {
                    id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1, model = "gateway-model",
                    choices = new[] { new { index = 0, delta, finish_reason = finish } }, usage
                };
                if (!answered && toolName is not null)
                {
                    sb.Append(Data(Chunk(new { role = "assistant", tool_calls = new[] { new { index = 0, id = "call_1", type = "function", function = new { name = toolName, arguments = "{}" } } } }, null)));
                    sb.Append(Data(Chunk(new { }, "tool_calls", new { prompt_tokens = 30, completion_tokens = 5, total_tokens = 35 })));
                }
                else
                {
                    sb.Append(Data(Chunk(new { role = "assistant", content = "The bridge said " }, null)));
                    sb.Append(Data(Chunk(new { content = "BRIDGE-RESULT-42" }, null)));
                    sb.Append(Data(Chunk(new { }, "stop", new { prompt_tokens = 40, completion_tokens = 9, total_tokens = 49 })));
                }
                sb.Append("data: [DONE]\n\n");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.Close(Encoding.UTF8.GetBytes(sb.ToString()), false);
            }
            catch
            {
                try { context.Response.Abort(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            try { await _loop; } catch { }
        }
    }

    [Fact]
    public async Task OpenCodeReachesAnOpenAiCompatibleGatewayThroughACustomProvider()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_OPENCODE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_OPENCODE.");
        await using var model = new ChatScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai-compatible", ApiKey = "gateway-key", BaseUrl = model.Url, Models = ["gateway-model"] }]
                }
            ]
        };
        options.Validate();
        var gateway = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = "gateway-model", SystemPrompt = "Use the tools you are given."
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway, Usage = usage };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.OpenCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        string? failure = null;
        try
        {
            await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);
        }
        catch (Exception ex) { failure = ex.Message; }

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests.Select(r => r[..Math.Min(r.Length, 700)]));
        Assert.True(failure is null && gateway.Calls.Contains("echo_thing"),
            $"failure={failure}; calls={string.Join(",", gateway.Calls)}; output={output}\nRequests:\n{requests}");
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        Assert.Contains(model.Requests, r => r.Contains("[auth=Bearer gateway-key]", StringComparison.Ordinal));
        Assert.NotNull(usage.Total);
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
    }

    [Fact]
    public async Task CodexResumesItsOwnSessionAndSendsOnlyTheNewTurn()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable,
                    Resume = new CliResumeOptions { Enabled = true, TtlMinutes = 30 },
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["gpt-5.5"] }]
                }
            ]
        };
        options.Validate();
        var sessions = new Lari.AI.Runtime.Agents.Execution.Cli.InMemoryCliSessionStore();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, sessions));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "gpt-5.5"
        };

        async Task<string> Turn(string input, params string[] history)
        {
            var context = new AgentExecutionContext(agent,
                new AgentRunRequest(AgentId.Create(), input) { TenantId = "t", SessionId = "lari-session-1" }, AgentRunId.Create(), RuntimeLimits.Default)
            {
                ToolGateway = new ScriptedGateway(), Usage = new AgentExecutionUsage(),
                History = history.Select((text, index) => new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(
                    Guid.NewGuid(), Guid.NewGuid(),
                    index % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant, DateTimeOffset.UtcNow) { Content = text }).ToArray()
            };
            var text = new StringBuilder();
            await foreach (var part in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) text.Append(part);
            return text.ToString();
        }

        await Turn("FIRST-TURN-QUESTION call echo_thing");
        int before;
        lock (model.Bodies) before = model.Bodies.Count;

        await Turn("SECOND-TURN-QUESTION", "FIRST-TURN-QUESTION call echo_thing", "LARI-REPLAYED-ANSWER");

        string secondTurn;
        lock (model.Bodies) secondTurn = string.Join("\n", model.Bodies.Skip(before));
        // The earlier turn reached the model through Codex's own thread, and Lari did not replay its transcript.
        Assert.Contains("FIRST-TURN-QUESTION", secondTurn);
        Assert.Contains("SECOND-TURN-QUESTION", secondTurn);
        Assert.DoesNotContain("LARI-REPLAYED", secondTurn);
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));
    }

    [Fact]
    public async Task ClaudeCodeResumesItsOwnSessionAndSendsOnlyTheNewTurn()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 120,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = executable,
                    Resume = new CliResumeOptions { Enabled = true, TtlMinutes = 30 },
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        options.Validate();
        var sessions = new Lari.AI.Runtime.Agents.Execution.Cli.InMemoryCliSessionStore();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, sessions));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "claude-sonnet-5-5"
        };

        async Task<string> Turn(string input, params string[] history)
        {
            var context = new AgentExecutionContext(agent,
                new AgentRunRequest(AgentId.Create(), input) { TenantId = "t", SessionId = "lari-session-1" }, AgentRunId.Create(), RuntimeLimits.Default)
            {
                ToolGateway = new ScriptedGateway(), Usage = new AgentExecutionUsage(),
                History = history.Select((text, index) => new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(
                    Guid.NewGuid(), Guid.NewGuid(),
                    index % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant, DateTimeOffset.UtcNow) { Content = text }).ToArray()
            };
            var text = new StringBuilder();
            await foreach (var part in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) text.Append(part);
            return text.ToString();
        }

        var first = await Turn("FIRST-TURN-QUESTION call echo_thing");
        Assert.Contains("BRIDGE-RESULT-42", first);
        int before;
        lock (model.Requests) before = model.Requests.Count;

        await Turn("SECOND-TURN-QUESTION", "FIRST-TURN-QUESTION call echo_thing", "LARI-REPLAYED-ANSWER");

        string secondTurnRequests;
        lock (model.Requests) secondTurnRequests = string.Join("\n", model.Requests.Skip(before));
        // The earlier turn reached the model through Claude Code's own session, and Lari did not replay its transcript.
        Assert.Contains("FIRST-TURN-QUESTION", secondTurnRequests);
        Assert.Contains("SECOND-TURN-QUESTION", secondTurnRequests);
        Assert.DoesNotContain("LARI-REPLAYED", secondTurnRequests);
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));
    }

    [Fact]
    public async Task CodexResumedTurnReportsOnlyItsOwnUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable,
                    Resume = new CliResumeOptions { Enabled = true, TtlMinutes = 30 },
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["gpt-5.5"] }]
                }
            ]
        };
        options.Validate();
        var sessions = new Lari.AI.Runtime.Agents.Execution.Cli.InMemoryCliSessionStore();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, sessions));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "gpt-5.5"
        };

        async Task<Lari.AI.Core.Billing.Domain.TokenUsage> Turn(string input, params string[] history)
        {
            var usage = new AgentExecutionUsage();
            var context = new AgentExecutionContext(agent,
                new AgentRunRequest(AgentId.Create(), input) { TenantId = "t", SessionId = "lari-session-1" }, AgentRunId.Create(), RuntimeLimits.Default)
            {
                ToolGateway = new ScriptedGateway(), Usage = usage,
                History = history.Select((text, index) => new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(
                    Guid.NewGuid(), Guid.NewGuid(),
                    index % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant, DateTimeOffset.UtcNow) { Content = text }).ToArray()
            };
            await foreach (var _ in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) { }
            return usage.Total!;
        }

        // Two plain turns against an endpoint that reports the same usage for every request: a CLI that reports per attempt
        // gives about the same numbers twice, one that reports the conversation's running total gives a second turn about twice the first.
        var first = await Turn("PLAIN-FIRST-QUESTION");
        var second = await Turn("PLAIN-SECOND-QUESTION", "PLAIN-FIRST-QUESTION", "LARI-REPLAYED-ANSWER");

        Assert.True(second.InputTokens <= first.InputTokens * 1.5, $"input {first.InputTokens} then {second.InputTokens}");
        Assert.True(second.OutputTokens <= first.OutputTokens * 1.5, $"output {first.OutputTokens} then {second.OutputTokens}");
    }

    [Fact]
    public async Task ClaudeCodeResumedTurnReportsOnlyItsOwnUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 120,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = executable,
                    Resume = new CliResumeOptions { Enabled = true, TtlMinutes = 30 },
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        options.Validate();
        var sessions = new Lari.AI.Runtime.Agents.Execution.Cli.InMemoryCliSessionStore();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, sessions));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "claude-sonnet-5-5"
        };

        async Task<Lari.AI.Core.Billing.Domain.TokenUsage> Turn(string input, params string[] history)
        {
            var usage = new AgentExecutionUsage();
            var context = new AgentExecutionContext(agent,
                new AgentRunRequest(AgentId.Create(), input) { TenantId = "t", SessionId = "lari-session-1" }, AgentRunId.Create(), RuntimeLimits.Default)
            {
                ToolGateway = new ScriptedGateway(), Usage = usage,
                History = history.Select((text, index) => new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(
                    Guid.NewGuid(), Guid.NewGuid(),
                    index % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant, DateTimeOffset.UtcNow) { Content = text }).ToArray()
            };
            await foreach (var _ in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) { }
            return usage.Total!;
        }

        // Two plain turns against an endpoint that reports the same usage for every request: a CLI that reports per attempt
        // gives about the same numbers twice, one that reports the conversation's running total gives a second turn about twice the first.
        var first = await Turn("PLAIN-FIRST-QUESTION");
        var second = await Turn("PLAIN-SECOND-QUESTION", "PLAIN-FIRST-QUESTION", "LARI-REPLAYED-ANSWER");

        Assert.True(second.InputTokens <= first.InputTokens * 1.5, $"input {first.InputTokens} then {second.InputTokens}");
        Assert.True(second.OutputTokens <= first.OutputTokens * 1.5, $"output {first.OutputTokens} then {second.OutputTokens}");
    }

    private const string AnswerSchema = """{"type":"object","properties":{"result":{"type":"string"}},"required":["result"],"additionalProperties":false}""";

    [Theory]
    [InlineData("""{"result":"BRIDGE-RESULT-42"}""", true)]
    [InlineData("The bridge said BRIDGE-RESULT-42", false)]
    public async Task CodexWithAnOutputSchemaAcceptsConformingJsonAndFailsTheRunOtherwise(string answer, bool valid)
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript { Answer = answer };
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable, OutputSchema = AnswerSchema,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["gpt-5.5"] }]
                }
            ]
        };
        options.Validate();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "gpt-5.5"
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = new ScriptedGateway(), Usage = new AgentExecutionUsage() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        async Task Run() { await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text); }
        if (valid)
        {
            await Run();
            Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        }
        else
        {
            var error = await Assert.ThrowsAsync<Lari.AI.Core.Shared.Errors.LariException>(Run);
            Assert.Contains("output schema", error.Message);
            Assert.DoesNotContain("BRIDGE-RESULT-42", error.Message);
        }
    }

    [Fact]
    public async Task CodexReachesAnAzureStyleEndpointWithTheApiVersionAndKeyHeader()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable,
                    Connections = [new CliConnectionOptions
                    {
                        Id = "c", Provider = "azure-openai", ApiKey = "scripted-key", BaseUrl = model.Url + "/openai",
                        ApiVersion = "2025-01-01", Models = ["my-deployment"]
                    }]
                }
            ]
        };
        options.Validate();
        var gateway = new ScriptedGateway();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "my-deployment"
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway, Usage = new AgentExecutionUsage() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);

        string[] requests;
        lock (model.Requests) requests = [.. model.Requests];
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        var posts = requests.Where(r => r.StartsWith("POST /v1/openai/responses", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(posts);
        Assert.All(posts, post =>
        {
            Assert.Contains("?api-version=2025-01-01", post);
            Assert.Contains("[api-key=scripted-key]", post);
        });
    }

    [Fact]
    public async Task OpenCodeStopsAtTheTokenCapAfterTheStepThatPassedIt()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_OPENCODE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_OPENCODE.");
        await using var model = new AnthropicScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Executable = executable,
                    MaxTokensPerAttempt = 20,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url + "/v1", Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "claude-sonnet-5-5"
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = new ScriptedGateway(), Usage = usage };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.OpenCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        var error = await Assert.ThrowsAsync<Lari.AI.Core.Shared.Errors.LariException>(async () =>
        {
            await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);
        });
        Assert.Equal(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded, error.Category);
        Assert.DoesNotContain("BRIDGE-RESULT-42", output.ToString());
        Assert.True(usage.LimitExceeded);
        Assert.True(usage.Total!.TotalTokens > 20);
    }

    [Fact]
    public async Task OpenCodeCallsABridgedToolAndStreamsTheAnswerWithUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_OPENCODE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_OPENCODE.");
        await using var model = new AnthropicScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url + "/v1", Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        options.Validate();
        var gateway = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = "claude-sonnet-5-5", SystemPrompt = "Use the tools you are given."
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway, Usage = usage };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.OpenCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        string? failure = null;
        try
        {
            await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);
        }
        catch (Exception ex) { failure = ex.Message; }

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests.Select(r => r[..Math.Min(r.Length, r.IndexOf("] ", StringComparison.Ordinal) + 1)]));
        Assert.True(failure is null && gateway.Calls.Contains("echo_thing"),
            $"failure={failure}; calls={string.Join(",", gateway.Calls)}; output={output}\nRequests:\n{requests}");
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        Assert.NotNull(usage.Total);
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
    }

    [Fact]
    public async Task CancellingAHungClaudeCodeAttemptStopsTheProcessTreeAndRemovesTheWorkspace()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript { Hang = true };
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 120,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "claude-sonnet-5-5"
            },
            new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(8));
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in backend.ExecuteAsync(context, cancel.Token)) { }
        });
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(40), "Cancellation did not stop the attempt promptly.");
        Assert.Empty(Directory.Exists(_root) ? Directory.GetDirectories(_root) : []);
        if (OperatingSystem.IsLinux())
        {
            // Nothing from this attempt may keep running: its processes carry the private workspace in their environment.
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            var leftovers = Directory.GetDirectories("/proc").Where(p => int.TryParse(Path.GetFileName(p), out _))
                .Where(p => { try { return File.ReadAllText(Path.Combine(p, "environ")).Contains(_root, StringComparison.Ordinal); } catch { return false; } })
                .ToArray();
            Assert.Empty(leftovers);
        }
    }

    /// <summary>
    /// A real model through OpenCode's Zen gateway. Needs a Zen key in <c>LARI_OPENCODE_ZEN_KEY</c> (never stored in the
    /// repository) and a free model in <c>LARI_OPENCODE_ZEN_MODEL</c> (for example <c>beam-free</c>).
    /// </summary>
    [Fact]
    public async Task OpenCodeAnswersWithAFreeZenModelAndReportsRealUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_OPENCODE");
        var key = Environment.GetEnvironmentVariable("LARI_OPENCODE_ZEN_KEY");
        var model = Environment.GetEnvironmentVariable("LARI_OPENCODE_ZEN_MODEL");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1"
            && !string.IsNullOrEmpty(executable) && !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(model),
            "Set LARI_CLI_LIVE=1, LARI_CLI_OPENCODE, LARI_OPENCODE_ZEN_KEY and LARI_OPENCODE_ZEN_MODEL.");
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "opencode", ApiKey = key, Models = [model!] }]
                }
            ]
        };
        options.Validate();
        var usage = new AgentExecutionUsage();
        var gateway = new ScriptedGateway();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = model, SystemPrompt = "You are terse."
            },
            new AgentRunRequest(AgentId.Create(), "Reply with exactly the word PONG and nothing else.") { TenantId = "t" },
            AgentRunId.Create(), RuntimeLimits.Default)
        { Usage = usage, ToolGateway = gateway };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.OpenCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);

        Assert.Contains("PONG", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(usage.Total);
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
        Assert.Equal(("opencode", model), usage.Route);
        Assert.Empty(Directory.Exists(_root) ? Directory.GetDirectories(_root) : []);
    }

    [Fact]
    public async Task OpenCodeCallsABridgedToolWithAFreeZenModel()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_OPENCODE");
        var key = Environment.GetEnvironmentVariable("LARI_OPENCODE_ZEN_KEY");
        var model = Environment.GetEnvironmentVariable("LARI_OPENCODE_ZEN_MODEL");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1"
            && !string.IsNullOrEmpty(executable) && !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(model),
            "Set LARI_CLI_LIVE=1, LARI_CLI_OPENCODE, LARI_OPENCODE_ZEN_KEY and LARI_OPENCODE_ZEN_MODEL.");
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "opencode", ApiKey = key, Models = [model!] }]
                }
            ]
        };
        var gateway = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = model, SystemPrompt = "You must use your tools when asked."
            },
            new AgentRunRequest(AgentId.Create(), "Call the echo_thing tool, then tell me exactly what it returned.") { TenantId = "t" },
            AgentRunId.Create(), RuntimeLimits.Default)
        { Usage = usage, ToolGateway = gateway };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.OpenCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);

        Assert.Contains("echo_thing", gateway.Calls);
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        Assert.NotNull(usage.Total);
    }

    [Fact]
    public async Task ClaudeCodeCallsABridgedToolAndStreamsTheAnswerWithUsage()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript();
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 120,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = executable, MaxBudgetUsd = 5m,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "scripted-key", BaseUrl = model.Url, Models = ["claude-sonnet-5-5"] }]
                }
            ]
        };
        options.Validate();
        var gateway = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c",
                ModelId = "claude-sonnet-5-5", SystemPrompt = "Use the tools you are given."
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway, Usage = usage };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var output = new StringBuilder();
        await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests);
        Assert.True(gateway.Calls.Contains("echo_thing"), "The bridged tool was never called. Requests:\n" + requests);
        Assert.Contains("BRIDGE-RESULT-42", output.ToString());
        Assert.NotNull(usage.Total);
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
        Assert.Empty(Directory.Exists(_root) ? Directory.GetDirectories(_root) : []);
    }

    // --- the same scripted endpoints, reached through the in-host metering gateway (not run without the CLIs) ---

    private (CliAgentOptions Options, AgentExecutionContext Context, ScriptedGateway Tools, AgentExecutionUsage Usage) GatewayAttempt(
        string kind, string provider, string executable, string model, string baseUrl, int tokenCap)
    {
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root, TimeoutSeconds = 150,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = kind, Executable = executable,
                    BudgetContainment = CliBudgetContainment.Gateway, MaxTokensPerAttempt = tokenCap,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = "scripted-key", BaseUrl = baseUrl, Models = [model] }]
                }
            ]
        };
        options.Validate();
        var tools = new ScriptedGateway();
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = kind, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = model, SystemPrompt = "Use the tools you are given."
            },
            new AgentRunRequest(AgentId.Create(), "call echo_thing") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = tools, Usage = usage };
        return (options, context, tools, usage);
    }

    private static async Task<(string Output, Exception? Failure)> Drain(CliAgentExecutionBackend backend, AgentExecutionContext context)
    {
        var output = new StringBuilder();
        try
        {
            await foreach (var text in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) output.Append(text);
            return (output.ToString(), null);
        }
        catch (Exception ex) { return (output.ToString(), ex); }
    }

    [Fact]
    public async Task ClaudeCodeThroughTheMeteringGatewayReachesTheScriptedEndpointWithoutTheRealKeyAndIsMeteredPerCall()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript();
        var (options, context, tools, usage) = GatewayAttempt(AgentExecutionKinds.ClaudeCode, "anthropic", executable!, "claude-sonnet-5-5", model.Url, tokenCap: 200_000);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var (output, failure) = await Drain(backend, context);

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests);
        Assert.True(failure is null && tools.Calls.Contains("echo_thing"), $"failure={failure?.Message}; output={output}\nRequests:\n{requests}");
        Assert.Contains("BRIDGE-RESULT-42", output);
        Assert.True(usage.GatewayMetered);
        Assert.NotNull(usage.Total);
        // Counted from the model responses that went through the gateway, not from what the CLI reports about itself.
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
    }

    [Fact]
    public async Task ClaudeCodeThroughTheMeteringGatewayIsStoppedBeforeACallThatDoesNotFitTheCap()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CLAUDE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CLAUDE.");
        await using var model = new AnthropicScript();
        // Below the smallest bound of a Claude Code call (its declared max_tokens alone is larger), so no call is admitted.
        var (options, context, _, usage) = GatewayAttempt(AgentExecutionKinds.ClaudeCode, "anthropic", executable!, "claude-sonnet-5-5", model.Url, tokenCap: 50);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var (_, failure) = await Drain(backend, context);

        var error = Assert.IsType<Lari.AI.Core.Shared.Errors.LariException>(failure);
        Assert.Equal(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded, error.Category);
        Assert.True(usage.LimitExceeded);
        lock (model.Requests) Assert.DoesNotContain(model.Requests, request => request.Contains("/messages", StringComparison.Ordinal) && request.Contains("echo_thing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CodexThroughTheMeteringGatewayReachesTheScriptedEndpointAndIsMeteredPerCall()
    {
        var executable = Environment.GetEnvironmentVariable("LARI_CLI_CODEX");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and LARI_CLI_CODEX.");
        await using var model = new OpenAiScript();
        var (options, context, tools, usage) = GatewayAttempt(AgentExecutionKinds.Codex, "openai", executable!, "gpt-5.5", model.Url, tokenCap: 200_000);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        var (output, failure) = await Drain(backend, context);

        string requests;
        lock (model.Requests) requests = string.Join("\n---\n", model.Requests);
        Assert.True(failure is null && tools.Calls.Contains("echo_thing"), $"failure={failure?.Message}; output={output}\nRequests:\n{requests}");
        Assert.Contains("BRIDGE-RESULT-42", output);
        Assert.True(usage.GatewayMetered);
        Assert.NotNull(usage.Total);
        Assert.True(usage.Total!.InputTokens > 0 && usage.Total.OutputTokens > 0);
    }
}
