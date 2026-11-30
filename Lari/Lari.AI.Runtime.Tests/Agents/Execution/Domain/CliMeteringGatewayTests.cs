using System.Net;
using System.Net.Sockets;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A scripted loopback upstream: records every request and answers from a delegate, optionally in timed pieces.</summary>
internal sealed class ScriptedUpstream : IAsyncDisposable
{
    public sealed record Received(string Method, string Target, Dictionary<string, string> Headers, string Body);

    public sealed record Reply(int Status, string ContentType, Func<Func<string, Task>, Task> Write);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<Received, Reply> _script;
    private readonly List<Task> _handlers = [];

    public ScriptedUpstream(Func<Received, Reply> script)
    {
        _script = script;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(AcceptAsync);
    }

    public string Url { get; }
    public List<Received> Requests { get; } = [];

    public static Reply Json(int status, string body) => new(status, "application/json", write => write(body));

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_handlers) _handlers.Add(Task.Run(() => HandleAsync(client)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new List<byte>();
                var chunk = new byte[4096];
                int end;
                while ((end = IndexOf(buffer)) < 0)
                {
                    var read = await stream.ReadAsync(chunk, _stop.Token);
                    if (read == 0) return;
                    buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                }
                var lines = Encoding.ASCII.GetString(buffer.GetRange(0, end).ToArray()).Split("\r\n");
                var first = lines[0].Split(' ');
                var headers = lines.Skip(1).Where(line => line.Contains(':'))
                    .ToDictionary(line => line[..line.IndexOf(':')].Trim().ToLowerInvariant(), line => line[(line.IndexOf(':') + 1)..].Trim());
                var length = headers.TryGetValue("content-length", out var text) ? int.Parse(text) : 0;
                while (buffer.Count - (end + 4) < length)
                {
                    var read = await stream.ReadAsync(chunk, _stop.Token);
                    if (read == 0) return;
                    buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                }
                var body = Encoding.UTF8.GetString(buffer.GetRange(end + 4, length).ToArray());
                var request = new Received(first[0], first[1], headers, body);
                lock (Requests) Requests.Add(request);
                var reply = _script(request);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\nConnection: close\r\n\r\n"), _stop.Token);
                await reply.Write(async piece =>
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(piece), _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                });
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static int IndexOf(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n') return i;
        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] pending;
        lock (_handlers) pending = _handlers.ToArray();
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
    }
}

/// <summary>The in-host metering gateway, against a scripted upstream.</summary>
public sealed class CliMeteringGatewayTests
{
    private const string RealKey = "sk-real-provider-key";

    // No proxy: another test sets HTTP_PROXY for a moment, and a default client created in that window keeps it for the whole process.
    private static HttpClient NewClient() => new(new SocketsHttpHandler { UseProxy = false });

    private static string AnthropicUsage(int input, int output) =>
        $"{{\"id\":\"m\",\"type\":\"message\",\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output}}}}}";

    private static string Messages(int maxTokens = 300) => $"{{\"model\":\"m\",\"max_tokens\":{maxTokens},\"messages\":[{{\"role\":\"user\",\"content\":\"hi\"}}]}}";

    private static CliMeteringGateway Start(ScriptedUpstream upstream, AgentExecutionUsage usage, string provider = "anthropic",
        CliGatewayOptions? options = null, string kind = AgentExecutionKinds.ClaudeCode, string path = "") =>
        CliMeteringGateway.Start(kind, new CliGatewayUpstream(provider, new Uri(upstream.Url + path), RealKey), usage,
            options ?? new CliGatewayOptions(), TimeSpan.FromSeconds(30));

    private static HttpRequestMessage Post(CliMeteringGateway gateway, string path, string body, string? token = null, string header = "x-api-key")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, gateway.BaseUrl + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (header == "Authorization") request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (token ?? gateway.Token));
        else request.Headers.TryAddWithoutValidation(header, token ?? gateway.Token);
        return request;
    }

    [Fact]
    public async Task TwoCallsAreMeteredAndTheThirdIsRefusedWithAProviderShapedError()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(300, 100)));
        var usage = new AgentExecutionUsage();
        usage.SetLimit(1000);
        var limitReached = 0;
        usage.OnLimitReached(() => Interlocked.Increment(ref limitReached));
        await using var gateway = Start(upstream, usage);
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        for (var call = 0; call < 2; call++)
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, "/v1/messages", Messages()), token)).StatusCode);
        Assert.Equal(0, limitReached);
        var refused = await client.SendAsync(Post(gateway, "/v1/messages", Messages()), token);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("\"type\":\"error\"", await refused.Content.ReadAsStringAsync(token));
        Assert.Equal(2, upstream.Requests.Count);
        Assert.Equal(800, usage.Total!.TotalProcessedTokens);
        Assert.True(usage.LimitExceeded);
        Assert.Equal(1, limitReached);
        Assert.True(usage.GatewayMetered);
    }

    [Fact]
    public async Task TheRefusalForOpenAiFamiliesUsesTheOpenAiErrorShape()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, "{}"));
        var usage = new AgentExecutionUsage();
        usage.SetLimit(50);
        await using var gateway = Start(upstream, usage, "openai", path: "/v1");
        using var client = NewClient();

        var refused = await client.SendAsync(Post(gateway, "/responses", "{\"max_output_tokens\":500}", header: "Authorization"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("\"error\":{", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task TheRealCredentialIsInjectedUpstreamAndTheAttemptTokenNeverReachesIt()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1, 1)));
        await using var gateway = Start(upstream, new AgentExecutionUsage());
        using var client = NewClient();
        var request = Post(gateway, "/v1/messages?beta=true", Messages());
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        await client.SendAsync(request, TestContext.Current.CancellationToken);

        var seen = Assert.Single(upstream.Requests);
        Assert.Equal("/v1/messages?beta=true", seen.Target);
        Assert.Equal(RealKey, seen.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", seen.Headers["anthropic-version"]);
        Assert.Equal("identity", seen.Headers["accept-encoding"]);
        Assert.DoesNotContain(gateway.Token, string.Join("\n", seen.Headers.Values));
    }

    [Theory]
    [InlineData("openai", "authorization", "Bearer " + RealKey)]
    [InlineData("azure-openai", "api-key", RealKey)]
    [InlineData("openrouter", "authorization", "Bearer " + RealKey)]
    public async Task EachFamilyGetsItsOwnCredentialHeader(string provider, string header, string expected)
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, "{\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}"));
        await using var gateway = Start(upstream, new AgentExecutionUsage(), provider, path: "/openai");
        using var client = NewClient();

        var response = await client.SendAsync(Post(gateway, "/responses?api-version=2025", "{}",
            header: provider == "azure-openai" ? "api-key" : "Authorization"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = Assert.Single(upstream.Requests);
        Assert.Equal(expected, seen.Headers[header]);
        Assert.Equal("/openai/responses?api-version=2025", seen.Target);
        Assert.DoesNotContain(gateway.Token, string.Join("\n", seen.Headers.Values));
    }

    [Fact]
    public async Task ARequestWithoutTheRightTokenGets401BeforeItsBodyIsRead()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1, 1)));
        await using var gateway = Start(upstream, new AgentExecutionUsage());
        var port = new Uri(gateway.BaseUrl).Port;

        // Headers announce a large body that is never sent: an answer can only come from a gateway that did not wait for it.
        using var raw = new TcpClient();
        await raw.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        var stream = raw.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: wrong\r\nContent-Length: 100000\r\n\r\n"), TestContext.Current.CancellationToken);
        var answer = await ReadAllAsync(stream);

        Assert.StartsWith("HTTP/1.1 401", answer);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData("POST", "/v1/complete")]
    [InlineData("GET", "/v1/messages")]
    [InlineData("POST", "/v1/messages/../../admin")]
    [InlineData("DELETE", "/v1/messages")]
    public async Task ApathOrMethodOutsideTheAllowlistGets404(string method, string path)
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1, 1)));
        await using var gateway = Start(upstream, new AgentExecutionUsage());
        using var client = NewClient();
        var request = new HttpRequestMessage(new HttpMethod(method), gateway.BaseUrl + path);
        request.Headers.TryAddWithoutValidation("x-api-key", gateway.Token);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task ABodyOverTheLimitGets413WhetherSizedOrChunked()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1, 1)));
        await using var gateway = Start(upstream, new AgentExecutionUsage(), options: new CliGatewayOptions { MaxRequestBytes = 2048 });
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        var sized = await client.SendAsync(Post(gateway, "/v1/messages", new string('x', 4096)), token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, sized.StatusCode);

        using var raw = new TcpClient();
        await raw.ConnectAsync(IPAddress.Loopback, new Uri(gateway.BaseUrl).Port, token);
        var stream = raw.GetStream();
        var payload = new string('x', 4096);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: {gateway.Token}\r\nTransfer-Encoding: chunked\r\n\r\n{payload.Length:x}\r\n{payload}\r\n0\r\n\r\n"), token);
        Assert.StartsWith("HTTP/1.1 413", await ReadAllAsync(stream));
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task OnlyTheConfiguredNumberOfUpstreamRequestsRunAtOnceAndTheRestWait()
    {
        var release = new TaskCompletionSource();
        await using var upstream = new ScriptedUpstream(_ => new ScriptedUpstream.Reply(200, "application/json", async write =>
        {
            await release.Task;
            await write(AnthropicUsage(1, 1));
        }));
        await using var gateway = Start(upstream, new AgentExecutionUsage(), options: new CliGatewayOptions { MaxConcurrentUpstream = 2 });
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        var calls = Enumerable.Range(0, 3).Select(_ => client.SendAsync(Post(gateway, "/v1/messages", Messages()), token)).ToArray();
        await WaitUntilAsync(() => upstream.Requests.Count == 2);
        await Task.Delay(300, token);
        Assert.Equal(2, upstream.Requests.Count);

        release.SetResult();
        foreach (var call in calls) Assert.Equal(HttpStatusCode.OK, (await call).StatusCode);
        Assert.Equal(3, upstream.Requests.Count);
    }

    [Fact]
    public async Task AnAnthropicStreamIsForwardedAsItArrivesAndItsUsageIsMeteredFromTheEvents()
    {
        var second = new TaskCompletionSource();
        await using var upstream = new ScriptedUpstream(_ => new ScriptedUpstream.Reply(200, "text/event-stream", async write =>
        {
            await write("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":25,\"cache_read_input_tokens\":5,\"output_tokens\":1}}}\n\n");
            // The rest is only sent once the client has seen the first event: a gateway that buffers would deadlock here.
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await write("event: message_delta\ndata: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":15}}\n\n");
        }));
        var usage = new AgentExecutionUsage();
        await using var gateway = Start(upstream, usage);
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        using var response = await client.SendAsync(Post(gateway, "/v1/messages", Messages()), HttpCompletionOption.ResponseHeadersRead, token);
        await using var body = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[256];
        var read = await body.ReadAsync(buffer, token);
        Assert.Contains("message_start", Encoding.UTF8.GetString(buffer, 0, read));
        second.SetResult();
        var rest = await new StreamReader(body).ReadToEndAsync(token);

        Assert.Contains("message_delta", rest);
        Assert.Equal(new Lari.AI.Core.Billing.Domain.TokenUsage(25, 15, 5), usage.Total);
    }

    [Fact]
    public async Task OpenAiResponsesAndChatCompletionStreamsAreMeteredWithTheCachedPartBilledOnce()
    {
        var chunks = new Queue<string>(
        [
            "data: {\"type\":\"response.created\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":100,\"output_tokens\":20,\"input_tokens_details\":{\"cached_tokens\":40},\"output_tokens_details\":{\"reasoning_tokens\":5}}}}\n\ndata: [DONE]\n\n",
            "data: {\"choices\":[]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":7}}\n\ndata: [DONE]\n\n"
        ]);
        await using var upstream = new ScriptedUpstream(_ => new ScriptedUpstream.Reply(200, "text/event-stream", write => write(chunks.Dequeue())));
        var usage = new AgentExecutionUsage();
        await using var gateway = Start(upstream, usage, "openai", kind: AgentExecutionKinds.Codex, path: "/v1");
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        await (await client.SendAsync(Post(gateway, "/responses", "{\"max_output_tokens\":100}", header: "Authorization"), token)).Content.ReadAsStringAsync(token);
        Assert.Equal(new Lari.AI.Core.Billing.Domain.TokenUsage(60, 20, 40, null, 5), usage.Total);

        await (await client.SendAsync(Post(gateway, "/chat/completions", "{\"stream\":true}", header: "Authorization"), token)).Content.ReadAsStringAsync(token);
        Assert.Equal(60 + 10, usage.Total!.InputTokens);
        Assert.Equal(20 + 7, usage.Total.OutputTokens);
    }

    [Fact]
    public async Task AResponseWithUnreadableUsageIsMeteredAtTheAdmissionBoundSoTheNextCallIsRefusedSooner()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, "{\"content\":[]}"));
        var usage = new AgentExecutionUsage();
        usage.SetLimit(1000);
        await using var gateway = Start(upstream, usage);
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;
        var body = Messages(400);
        var bound = CliMeteringGateway.AdmissionBound(Encoding.UTF8.GetBytes(body));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, "/v1/messages", body), token)).StatusCode);
        Assert.Equal(bound, usage.Total!.TotalProcessedTokens);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, "/v1/messages", body), token)).StatusCode);
        // 2 x bound used: with the real usage (a few tokens) a third call would have fit, at the bound it does not.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(Post(gateway, "/v1/messages", body), token)).StatusCode);
    }

    [Fact]
    public async Task UpstreamErrorsPassThroughAndConsumeNothing()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(529, "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\"}}"));
        var usage = new AgentExecutionUsage();
        usage.SetLimit(1000);
        await using var gateway = Start(upstream, usage);
        using var client = NewClient();

        var response = await client.SendAsync(Post(gateway, "/v1/messages", Messages()), TestContext.Current.CancellationToken);

        Assert.Equal(529, (int)response.StatusCode);
        Assert.Contains("overloaded_error", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Null(usage.Total);
        Assert.False(usage.LimitExceeded);
    }

    [Fact]
    public async Task AnUnreachableUpstreamAnswers502()
    {
        var dead = new TcpListener(IPAddress.Loopback, 0);
        dead.Start();
        var port = ((IPEndPoint)dead.LocalEndpoint).Port;
        dead.Stop();
        await using var gateway = CliMeteringGateway.Start(AgentExecutionKinds.ClaudeCode,
            new CliGatewayUpstream("anthropic", new Uri($"http://127.0.0.1:{port}"), RealKey), new AgentExecutionUsage(),
            new CliGatewayOptions(), TimeSpan.FromSeconds(30));
        using var client = NewClient();

        var response = await client.SendAsync(Post(gateway, "/v1/messages", Messages()), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task TheGatewayStopsListeningWhenItIsDisposed()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1, 1)));
        var gateway = Start(upstream, new AgentExecutionUsage());
        var port = new Uri(gateway.BaseUrl).Port;
        using (var open = new TcpClient()) await open.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);

        await gateway.DisposeAsync();

        using var late = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await late.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACallInFlightWhenTheGatewayIsDisposedStillCountsItsUsage()
    {
        var release = new TaskCompletionSource();
        await using var upstream = new ScriptedUpstream(_ => new ScriptedUpstream.Reply(200, "application/json", async write =>
        {
            await release.Task;
            await write(AnthropicUsage(40, 10));
        }));
        var usage = new AgentExecutionUsage();
        var gateway = Start(upstream, usage);
        using var client = NewClient();
        var call = client.SendAsync(Post(gateway, "/v1/messages", Messages()), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => upstream.Requests.Count == 1);

        var disposing = gateway.DisposeAsync().AsTask();
        release.SetResult();
        await disposing;
        await call;

        Assert.Equal(50, usage.Total!.TotalProcessedTokens);
    }

    private static async Task<string> ReadAllAsync(NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        var text = new StringBuilder();
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0) text.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch (IOException) { }
        return text.ToString();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not reached in time.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
