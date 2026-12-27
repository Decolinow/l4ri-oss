using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// <c>ask_user_question</c> through the real host with a scripted model: start, ask, answer, dismiss, replace with a new message,
/// reload and a delegated specialist. What the host sends is compared with the recorded payloads that the web package's tests read,
/// so a change of the wire shape shows up on both sides. Set <c>LARI_UPDATE_WIRE_FIXTURES=1</c> to record them again.
/// </summary>
public sealed partial class CoreApiUserQuestionJourneyTests
{
    private const string Specialist = "VideoEditor";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly object Answers = new
    {
        answers = new object[]
        {
            new { selected = new[] { "16:9" }, other = (string?)null },
            new { selected = new[] { "Music" }, other = "<b>a logo</b>" }
        }
    };

    [Fact]
    public async Task AnAnsweredQuestionPausesResumesAndReloads()
    {
        await using var world = await World.CreateAsync();
        var (runId, sessionId) = await world.StartAsync("ask me about the video");
        await world.WaitForEventAsync(runId, "UserQuestionAsked");
        var recording = new JsonObject
        {
            ["pendingHistory"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history"),
            ["pendingHistoryEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events")
        };

        using var refused = await world.PostAsync($"/api/lari/runs/{runId}/questions/ask-1/answer", new { answers = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        // The live stream the chat follows, opened while the run waits and read to its end after the answer.
        using var socket = await world.SubscribeAsync(runId);
        using var accepted = await world.PostAsync($"/api/lari/runs/{runId}/questions/ask-1/answer", Answers);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var live = await ReadUntilAsync(socket, "RunCompleted");

        using var again = await world.PostAsync($"/api/lari/runs/{runId}/questions/ask-1/dismiss", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var runEvents = await world.GetAsync($"/api/lari/runs/{runId}/events");
        // The live stream and the events route must say the same thing, event for event.
        Assert.Equal(
            runEvents.AsArray().Select(node => node!.ToJsonString()),
            live.Select(node => node.ToJsonString()));
        recording["liveEvents"] = new JsonArray([.. live.Select(node => node.DeepClone())]);
        recording["history"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history");
        recording["historyEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events");

        WireRecording.Match("answered", recording);
    }

    [Fact]
    public async Task ADismissedQuestionResumesTheRunAndReloads()
    {
        await using var world = await World.CreateAsync();
        var (runId, sessionId) = await world.StartAsync("ask me about the video");
        await world.WaitForEventAsync(runId, "UserQuestionAsked");

        using var dismissed = await world.PostAsync($"/api/lari/runs/{runId}/questions/ask-1/dismiss", null);
        Assert.Equal(HttpStatusCode.OK, dismissed.StatusCode);
        await world.WaitForEventAsync(runId, "RunCompleted");

        WireRecording.Match("dismissed", new JsonObject
        {
            ["history"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history"),
            ["historyEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events")
        });
    }

    [Fact]
    public async Task ANewMessageEndsTheWaitingRunAndReloads()
    {
        await using var world = await World.CreateAsync();
        var (runId, sessionId) = await world.StartAsync("ask me about the video");
        await world.WaitForEventAsync(runId, "UserQuestionAsked");
        var asked = (await world.GetAsync($"/api/lari/runs/{runId}/events")).AsArray()
            .Single(node => (string?)node!["type"] == "UserQuestionAsked")!;

        var (next, _) = await world.StartAsync("never mind", sessionId);
        await world.WaitForEventAsync(next, "RunCompleted");

        WireRecording.Match("superseded", new JsonObject
        {
            // What a screen that was following the old run reads to bring its card up to date.
            ["eventsAfterQuestion"] = await world.GetAsync($"/api/lari/runs/{runId}/events?afterSequence={(long)asked["sequence"]!}"),
            ["history"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history"),
            ["historyEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events")
        });
    }

    [Fact]
    public async Task ADelegatedSpecialistAsksOnTheRootRunAndIsAnsweredThere()
    {
        await using var world = await World.CreateAsync(withSpecialist: true);
        var (runId, sessionId) = await world.StartAsync("delegate the video");
        await world.WaitForEventAsync(runId, "UserQuestionAsked");
        var recording = new JsonObject
        {
            ["pendingHistory"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history"),
            ["pendingHistoryEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events"),
            ["pendingRunEvents"] = await world.GetAsync($"/api/lari/runs/{runId}/events")
        };

        using var socket = await world.SubscribeAsync(runId);
        using var accepted = await world.PostAsync($"/api/lari/runs/{runId}/questions/ask-1/answer", Answers);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var live = await ReadUntilAsync(socket, "RunCompleted", runId);

        recording["liveEvents"] = new JsonArray([.. live.Select(node => node.DeepClone())]);
        recording["history"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history");
        recording["historyEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events");

        WireRecording.Match("delegated", recording);
    }

    [Fact]
    public async Task ANewMessageEndsAWaitingSpecialistToo()
    {
        await using var world = await World.CreateAsync(withSpecialist: true);
        var (runId, sessionId) = await world.StartAsync("delegate the video");
        await world.WaitForEventAsync(runId, "UserQuestionAsked");
        var recording = new JsonObject
        {
            ["pendingHistory"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history"),
            ["pendingHistoryEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events")
        };
        var asked = recording["pendingHistoryEvents"]!.AsArray().Single(node => (string?)node!["type"] == "UserQuestionAsked")!;

        var (next, _) = await world.StartAsync("never mind", sessionId);
        await world.WaitForEventAsync(next, "RunCompleted");
        recording["eventsAfterQuestion"] = await world.GetAsync($"/api/lari/runs/{runId}/events?afterSequence={(long)asked["sequence"]!}");
        recording["history"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history");
        recording["historyEvents"] = await world.GetAsync($"/api/lari/Sessions/{sessionId}/history/events");

        WireRecording.Match("delegatedSuperseded", recording);
    }

    private static async Task<List<JsonNode>> ReadUntilAsync(WebSocket socket, string type, Guid? rootRunId = null)
    {
        var events = new List<JsonNode>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            foreach (var record in (await ReceiveAsync(socket, timeout.Token)).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                var message = JsonNode.Parse(record)!;
                if ((int?)message["type"] != 1 || (string?)message["target"] != "OnEvent") continue;
                var runEvent = message["arguments"]![0]!.DeepClone();
                events.Add(runEvent);
                if ((string?)runEvent["type"] == type
                    && (rootRunId is null || Guid.Parse((string)runEvent["runId"]!) == rootRunId && runEvent["sourceRunId"] is null))
                {
                    return events;
                }
            }
        }
    }

    private static async Task<string> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.ToArray());
    }

    private sealed class World(Factory factory, CoreApiTestTenant tenant) : IAsyncDisposable
    {
        public static async Task<World> CreateAsync(bool withSpecialist = false)
        {
            var factory = new Factory();
            var tenant = await CoreApiTestTenant.CreateAsync(factory);
            if (withSpecialist)
            {
                await factory.Services.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(
                    new AgentDefinition
                    {
                        Id = new AgentId(Guid.NewGuid()),
                        VersionId = new AgentVersionId(Guid.NewGuid()),
                        Name = Specialist,
                        Description = "Edits videos.",
                        TenantId = tenant.TenantId,
                        ModelId = "test-core-model",
                        Tools = [UserQuestionTool.Descriptor]
                    },
                    Ct);
            }

            return new World(factory, tenant);
        }

        public async Task<(Guid RunId, Guid SessionId)> StartAsync(string input, Guid? sessionId = null)
        {
            using var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs", new { useDefaultAgent = true, input, sessionId, allowsUserQuestions = true }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return (body.GetProperty("runId").GetGuid(), body.GetProperty("sessionId").GetGuid());
        }

        public Task<HttpResponseMessage> PostAsync(string path, object? body)
            => tenant.Client.PostAsync(path, body is null ? null : JsonContent.Create(body), Ct);

        public async Task<JsonNode> GetAsync(string path)
        {
            using var response = await tenant.Client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        }

        /// <summary>Waits for an event of the run itself, not one projected from a specialist.</summary>
        public async Task WaitForEventAsync(Guid runId, string type)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var seen = string.Empty;
            try
            {
                while (true)
                {
                    var events = (await GetAsync($"/api/lari/runs/{runId}/events")).AsArray();
                    seen = string.Join(", ", events.Select(node => $"{node!["type"]} {node["message"]}"));
                    if (events.Any(node => (string?)node!["type"] == type
                        && (type == "UserQuestionAsked" || node["sourceRunId"] is null)))
                    {
                        return;
                    }

                    await Task.Delay(50, timeout.Token);
                }
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
            {
                Assert.Fail($"No {type} event. Seen: {seen}");
            }
        }

        public async Task<WebSocket> SubscribeAsync(Guid runId)
        {
            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
                request.Headers["Authorization"] = tenant.Client.DefaultRequestHeaders.Authorization!.ToString();
            var socket = await client.ConnectAsync(new Uri("ws://localhost/hubs/lari/runs"), Ct);
            await SendAsync(socket, """{"protocol":"json","version":1}""");
            await ReceiveAsync(socket, Ct);
            await SendAsync(socket, JsonSerializer.Serialize(
                new { type = 1, invocationId = "1", target = "SubscribeRun", arguments = new object?[] { runId, null } }));
            return socket;
        }

        private static Task SendAsync(WebSocket socket, string record)
            => socket.SendAsync(Encoding.UTF8.GetBytes(record + "\u001e"), WebSocketMessageType.Text, endOfMessage: true, Ct);

        public async ValueTask DisposeAsync()
        {
            await tenant.DisposeAsync();
            await factory.DisposeAsync();
        }
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-question-api-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "test-core-chat");
            builder.UseSetting("DefaultAgent:ModelId", "test-core-model");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new Provider(new ScriptedChatClient()));
            });
        }
    }

    private sealed class Provider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["test-core-chat"];

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    /// <summary>
    /// A model that answers by what was said last: after a tool result it repeats the result; "delegate" hands the work to the
    /// specialist; "ask me" asks two questions; anything else is echoed.
    /// </summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [Reply([.. messages], options)])));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Reply([.. messages], options)]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private static AIContent Reply(List<ChatMessage> history, ChatOptions? options)
        {
            if (history[^1].Contents.OfType<FunctionResultContent>().LastOrDefault() is { } result)
            {
                return new TextContent($"Got: {result.Result}");
            }

            var input = history.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty;
            var tools = options?.Tools?.Select(tool => tool.Name).ToArray() ?? [];
            if (input.StartsWith("delegate", StringComparison.Ordinal)
                && tools.FirstOrDefault(name => name.StartsWith("delegate_to_", StringComparison.Ordinal)) is { } delegation)
            {
                return new FunctionCallContent("delegate-1", delegation, new Dictionary<string, object?> { ["task"] = "ask me about the video" });
            }

            if (input.Contains("ask me", StringComparison.Ordinal) && tools.Contains(UserQuestionTool.Name))
            {
                return new FunctionCallContent("ask-1", UserQuestionTool.Name, new Dictionary<string, object?>
                {
                    ["questions"] = JsonSerializer.SerializeToElement(new object[]
                    {
                        new
                        {
                            header = "Format",
                            question = "Which format should the video use?",
                            options = new object[]
                            {
                                new { label = "9:16 (Recommended)", description = "Vertical, for Reels and Shorts." },
                                new { label = "16:9", description = "Landscape." }
                            }
                        },
                        new
                        {
                            header = "Extras",
                            question = "Which extras do you want?",
                            multiSelect = true,
                            options = new object[] { new { label = "Captions" }, new { label = "Music" } }
                        }
                    })
                });
            }

            return new TextContent($"Echo: {input}");
        }
    }

    /// <summary>The recorded payloads, with ids and times made stable, in the web package's test fixtures.</summary>
    private static partial class WireRecording
    {
        private static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static void Match(string name, JsonObject recording)
        {
            var actual = Stabilize(recording.ToJsonString(Indented)) + "\n";
            var path = Path.Combine(RepositoryRoot(), "frontend", "packages", "web", "tests", "ui", "features", "chat", "userQuestionWire", $"{name}.json");
            if (Environment.GetEnvironmentVariable("LARI_UPDATE_WIRE_FIXTURES") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, actual);
                return;
            }

            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
        }

        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Lari.slnx"))) directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
        }

        private static string Stabilize(string json)
        {
            var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            json = Identifier().Replace(json, match =>
            {
                var key = match.Value.Replace("-", string.Empty, StringComparison.Ordinal);
                if (!ids.TryGetValue(key, out var number)) ids[key] = number = ids.Count + 1;
                return $"00000000-0000-0000-0000-{number:D12}";
            });
            // The expiry goes last: it must stay in the future, or the recorded questions read as expired.
            json = Instant().Replace(json, "2026-12-13T10:00:00+00:00");
            json = Expiry().Replace(json, "\"expiresAt\": \"2999-01-01T00:00:00+00:00\"");
            return Duration().Replace(json, "${key}1");
        }

        [GeneratedRegex("(?<![0-9a-f])(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})(?![0-9a-f])", RegexOptions.IgnoreCase)]
        private static partial Regex Identifier();

        [GeneratedRegex("\"expiresAt\": \"[^\"]*\"")]
        private static partial Regex Expiry();

        [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})")]
        private static partial Regex Instant();

        [GeneratedRegex("(?<key>\"[A-Za-z]*(Ms|Milliseconds)\": )[0-9.]+")]
        private static partial Regex Duration();
    }
}
