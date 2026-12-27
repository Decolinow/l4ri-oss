using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>A chat message that is too long for the model is saved as a file and the agent reads it with its file tools.</summary>
public sealed partial class CoreApiLargeChatInputJourneyTests
{
    [GeneratedRegex(@"Path for read_file/find_in_file/grep_search/get_file_info: (\S+)")]
    private static partial Regex PathPattern();

    [Fact]
    public async Task A200kMessageReachesTheModelAsPreviewAndPath_AndTheAgentReadsTheLinesItNeeds()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(ReadLinesThenAnswer(startLine: 4000, endLine: 4004));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file", "find_in_file"], ct);
        var text = Lines(8_000);
        Assert.True(text.Length >= 200_000);

        var run = await StartAsync(tenant.Client, agentId, text, null, ct);
        var done = await WaitAsync(factory, run.RunId, ct);
        Assert.Equal(AgentRunState.Completed, done.State);

        // The first model request carries the preview and the path, never the 200k text.
        var firstUser = model.UserText(0);
        Assert.True(firstUser.Length < 6_000, $"The model received {firstUser.Length} characters.");
        Assert.Contains(text[..1_000], firstUser, StringComparison.Ordinal);
        Assert.Contains("Characters: " + text.Length, firstUser, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/message-", firstUser, StringComparison.Ordinal);
        Assert.DoesNotContain(text[..20_000], firstUser, StringComparison.Ordinal);
        Assert.All(model.Requests, request => Assert.True(
            request.Sum(message => message.Text?.Length ?? 0) < 60_000, "No request may inline the long message."));

        // The model's read_file call opened the exact lines through the real tool pipeline.
        var toolResult = model.ToolResultText(1);
        Assert.Contains("Line 03999", toolResult, StringComparison.Ordinal);
        Assert.Contains("Line 04003", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("Line 04004", toolResult, StringComparison.Ordinal);

        // The chat shows the user's message as a preview with the facts about the file, and the full text on demand.
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);
        var userMessage = history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user");
        var largeInput = userMessage.GetProperty("largeInput");
        Assert.Equal(text.Length, largeInput.GetProperty("characters").GetInt64());
        Assert.Equal("File", largeInput.GetProperty("delivery").GetString());
        Assert.True(userMessage.GetProperty("content").GetString()!.Length <= 1_500);
        var full = await tenant.Client.GetFromJsonAsync<JsonElement>(
            $"/api/lari/sessions/{run.SessionId}/large-inputs/{largeInput.GetProperty("fileId").GetString()}", ct);
        Assert.Equal(text, full.GetProperty("text").GetString());
    }

    [Fact]
    public async Task ANewlineFree200kMessageIsReadableInPiecesThroughTheRealToolPipeline()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(messages =>
        {
            if (messages.Any(message => message.Contents.OfType<FunctionResultContent>().Any())) return Answer("done");
            var user = messages.Last(message => message.Role == ChatRole.User).Text;
            var perRead = int.Parse(Regex.Match(user, @"LinesPerRead: (\d+)").Groups[1].Value);
            var call = new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?>
            {
                ["filePath"] = PathPattern().Match(user).Groups[1].Value,
                ["startLine"] = 3,
                ["endLine"] = 2 + perRead
            });
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]));
        });
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var text = string.Concat(Enumerable.Range(0, 20_000).Select(index => $"w{index:D5} abc "));
        Assert.True(text.Length >= 200_000);
        Assert.DoesNotContain((char)10, text);

        var run = await StartAsync(tenant.Client, agentId, text, null, ct);
        Assert.Equal(AgentRunState.Completed, (await WaitAsync(factory, run.RunId, ct)).State);

        var result = model.ToolResultText(1);
        Assert.DoesNotContain("truncated", result, StringComparison.Ordinal);
        Assert.DoesNotContain("saved to", result, StringComparison.Ordinal);
        Assert.Contains("(Lines 3-", result, StringComparison.Ordinal);
        Assert.Matches(@"of (\d{3,})\) ---", result);
        // The text is not lost: the lines of the file, joined, are the original (the wrap points were spaces).
        var original = await File.ReadAllTextAsync(Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories).Single(), ct);
        Assert.Equal(text, original.Replace(((char)10).ToString(), string.Empty));
    }

    [Fact]
    public async Task ANewTurnInTheSameSessionSendsOnlyTheReference_NeverTheLongTextAgain()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var text = Lines(6_000);

        var first = await StartAsync(tenant.Client, agentId, text, null, ct);
        await WaitAsync(factory, first.RunId, ct);
        var second = await StartAsync(tenant.Client, agentId, "thanks, one more question", first.SessionId, ct);
        await WaitAsync(factory, second.RunId, ct);

        var secondRequest = model.Requests[^1];
        var all = string.Join("\n", secondRequest.Select(message => message.Text));
        Assert.Contains("--- LARGE USER MESSAGE (FULL TEXT SAVED AS A FILE) ---", all, StringComparison.Ordinal);
        Assert.Contains("thanks, one more question", all, StringComparison.Ordinal);
        Assert.True(all.Length < 12_000, $"The second turn sent {all.Length} characters.");
        Assert.DoesNotContain(text[..20_000], all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMessageJustUnderTheThresholdStaysInline_AndOneJustOverIsSaved()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model, new() { ["Lari:Chat:InlineInputCharacters"] = "5000" });
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);

        var under = new string('a', 5_000);
        await WaitAsync(factory, (await StartAsync(tenant.Client, agentId, under, null, ct)).RunId, ct);
        Assert.Contains(under, model.UserText(0), StringComparison.Ordinal);
        Assert.DoesNotContain("LARGE USER MESSAGE", model.UserText(0), StringComparison.Ordinal);

        var over = new string('b', 5_001);
        await WaitAsync(factory, (await StartAsync(tenant.Client, agentId, over, null, ct)).RunId, ct);
        Assert.Contains("LARGE USER MESSAGE", model.UserText(1), StringComparison.Ordinal);
        Assert.DoesNotContain(over, model.UserText(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMessageOverTheAbsoluteLimitIsRefusedWithADocumented413()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")), new() { ["Lari:Chat:MaxInputCharacters"] = "20000" });
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);

        using var atLimit = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = new string('x', 20_000) }, ct);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);

        using var over = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = new string('x', 20_001) }, ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
        var body = await over.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("input_too_large", body.GetProperty("code").GetString());
        Assert.Equal(20_000, body.GetProperty("maxCharacters").GetInt32());
        Assert.Contains("20,001", body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherTenantCannotReadTheSavedMessageOrItsFullText()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(owner.Client);
        await using var stranger = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(owner.Client, ["read_file"], ct);
        var run = await StartAsync(owner.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, run.RunId, ct);

        var history = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);
        var fileId = history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user")
            .GetProperty("largeInput").GetProperty("fileId").GetString();

        using var foreign = await stranger.Client.GetAsync($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var own = await owner.Client.GetAsync($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    public async Task ALongInlineAttachmentText_IsSavedLikeAMessage_AndShowsAsOneAttachmentAfterAReload()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var csv = Lines(3_000);

        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new
        {
            agentId,
            input = "Summarize the attached data",
            fileContents = new[] { new { fileName = "data.csv", content = csv, contentType = "text/csv" } }
        }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        await WaitAsync(factory, body.GetProperty("runId").GetGuid(), ct);

        var user = model.UserText(0);
        Assert.Contains("File: data.csv", user, StringComparison.Ordinal);
        Assert.Contains("LARGE USER MESSAGE", user, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/", user, StringComparison.Ordinal);
        Assert.DoesNotContain(csv[..20_000], user, StringComparison.Ordinal);
        Assert.Contains("Summarize the attached data", user, StringComparison.Ordinal);

        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{body.GetProperty("sessionId").GetGuid()}/history", ct);
        var message = history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user");
        Assert.Equal("Summarize the attached data", message.GetProperty("content").GetString()!.Trim());
        var attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray());
        Assert.Equal("data.csv", attachment.GetProperty("fileName").GetString());
        Assert.False(message.TryGetProperty("largeInput", out var large) && large.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task AnEarlierLongMessage_IsRewrittenForAnAgentWithoutAFileTool_WhenTheConversationSwitchesAgent()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var reader = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var blind = await CreateAgentAsync(tenant.Client, [], ct);

        var first = await StartAsync(tenant.Client, reader, Lines(3_000), null, ct);
        await WaitAsync(factory, first.RunId, ct);
        var second = await StartAsync(tenant.Client, blind, "and now?", first.SessionId, ct);
        await WaitAsync(factory, second.RunId, ct);

        var all = string.Join((char)10, model.Requests[^1].Select(message => message.Text));
        Assert.Contains("--- LARGE USER MESSAGE ---", all, StringComparison.Ordinal);
        Assert.Contains("Line 00500 - ", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentWithoutAFileToolGetsTheTextThatFits_AndIsToldTheRestWasNot()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, [], ct);

        var run = await StartAsync(tenant.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, run.RunId, ct);

        var user = model.UserText(0);
        // More than the preview, less than the whole: the share of the window the attachments may fill.
        Assert.Contains("Line 00500 - ", user, StringComparison.Ordinal);
        Assert.DoesNotContain("Line 02999 - ", user, StringComparison.Ordinal);
        Assert.Contains("You have not seen the rest", user, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", user, StringComparison.Ordinal);
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);
        Assert.Equal("PreviewOnly", history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user")
            .GetProperty("largeInput").GetProperty("delivery").GetString());
    }

    private static string Lines(int count)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < count; index++) builder.Append("Line ").Append(index.ToString("D5")).Append(" - the quick brown fox jumps over the lazy dog\n");
        return builder.ToString();
    }

    private static string NewWorkspace()
        => Path.Combine(Path.GetTempPath(), "l4ri-large-input-journey", Guid.NewGuid().ToString("N"));

    private static CoreApiFactory Factory(string workingDirectory, ScriptedModel model, Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?> { ["Agent:WorkingDirectory"] = workingDirectory };
        if (settings is not null) foreach (var pair in settings) all[pair.Key] = pair.Value;
        return new CoreApiFactory
        {
            Settings = all,
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new ScriptedProvider(model));
            }
        };
    }

    private static Func<IReadOnlyList<ChatMessage>, ChatResponse> ReadLinesThenAnswer(int startLine, int endLine)
        => messages =>
        {
            if (messages.Any(message => message.Contents.OfType<FunctionResultContent>().Any())) return Answer("I read the lines you asked about.");
            var user = messages.Last(message => message.Role == ChatRole.User).Text;
            var path = PathPattern().Match(user).Groups[1].Value;
            var call = new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?>
            {
                ["filePath"] = path,
                ["startLine"] = startLine,
                ["endLine"] = endLine
            });
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]));
        };

    private static ChatResponse Answer(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static async Task EnableProviderAsync(HttpClient client)
    {
        using var response = await client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<Guid> CreateAgentAsync(HttpClient client, string[] tools, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "large-input-" + Guid.NewGuid().ToString("N")[..8],
            description = "Large chat input test agent",
            systemPrompt = "You answer from the files you are given.",
            chatClientName = "openrouter",
            modelId = "openai/gpt-4o-mini",
            temperature = 0.2,
            maxOutputTokens = 512,
            isEnabled = true,
            toolNames = tools,
            knowledgeBases = Array.Empty<string>(),
            tags = new[] { "large-input-test" }
        }, ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static async Task<StartedRun> StartAsync(HttpClient client, Guid agentId, string input, Guid? sessionId, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/lari/runs", new { agentId, input, sessionId }, ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return new StartedRun(body.GetProperty("runId").GetGuid(), body.GetProperty("sessionId").GetGuid());
    }

    private static async Task<AgentRun> WaitAsync(CoreApiFactory factory, Guid runId, CancellationToken ct)
    {
        var store = factory.Services.GetRequiredService<IRunStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var run = await store.GetAsync(new AgentRunId(runId), "default", timeout.Token);
            if (run is not null && run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut) return run;
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed record StartedRun(Guid RunId, Guid SessionId);

    private sealed class ScriptedProvider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;
        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    /// <summary>A chat client that records every request and answers from a script.</summary>
    private sealed class ScriptedModel(Func<IReadOnlyList<ChatMessage>, ChatResponse> script) : IChatClient
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests { get { lock (_gate) return _requests.ToArray(); } }

        public string UserText(int requestIndex) => Requests[requestIndex].Last(message => message.Role == ChatRole.User).Text ?? string.Empty;

        public string ToolResultText(int requestIndex)
            => string.Concat(Requests[requestIndex]
                .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                .Select(result => result.Result?.ToString()));

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var snapshot = messages.Select(message => message.Clone()).ToArray();
            if (options?.AdditionalProperties?.ContainsKey(Lari.AI.Runtime.Providers.Application.ModelAvailabilityService.ProbeOption) == true)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
            }

            lock (_gate) _requests.Add(snapshot);
            return Task.FromResult(script(snapshot));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, response.Messages.SelectMany(message => message.Contents).ToList());
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
