using System.Runtime.CompilerServices;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Tests.Tools;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.LargeInput;

/// <summary>A saved long message through the runtime: delegation, an approval pause and the history of later turns.</summary>
public sealed class LargeInputRuntimeTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "l4ri-large-input-runtime", Guid.NewGuid().ToString("N"));

    private static string Text(int rows)
        => string.Concat(Enumerable.Range(1, rows).Select(index => $"Row {index:D5} some content for the saved message\n"));

    private async Task<(LargeInputNotice Notice, string Text)> SaveAsync(string session)
    {
        var options = new ChatInputOptions();
        var store = new LocalLargeInputStore(new LocalAgentWorkspaceDirectory(_root), options);
        var text = Text(4_000);
        var outcome = await new LargeInputIntake(options, store).PrepareAsync(text, "tenant-a", "user-a", session, cancellationToken: TestContext.Current.CancellationToken);
        return (outcome.Notice!, text);
    }

    [Fact]
    public async Task ADelegatedChild_ReadsTheParentsSavedMessage_ButReceivesOnlyItsTask()
    {
        var session = Guid.NewGuid().ToString();
        var (notice, text) = await SaveAsync(session);
        var workspace = new LocalAgentWorkspaceDirectory(_root);
        var child = AgentDefinitions.CreateDefault("Reader", "Reads files.", tools: [new ToolDescriptor("read_file", "Read", [])]) with { TenantId = "tenant-a" };
        var parent = AgentDefinitions.CreateDefault("Boss", "Delegates.", delegationTargets: [child.Id]) with { TenantId = "tenant-a" };
        var registry = new InMemoryAgentRegistry([parent, child]);
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new FileSystemTools(_root, workspace), cancellationToken: TestContext.Current.CancellationToken);

        var childRequests = new List<List<ChatMessage>>();
        var client = new Script((messages, options) =>
        {
            var isChild = options?.Tools?.All(tool => !tool.Name.StartsWith("delegate_to_", StringComparison.Ordinal)) ?? true;
            var hasResult = messages.Any(message => message.Contents.OfType<FunctionResultContent>().Any());
            if (isChild)
            {
                childRequests.Add(messages.ToList());
                return hasResult
                    ? Reply("The rows are there.")
                    : Call("child-1", "read_file", new Dictionary<string, object?> { ["filePath"] = notice.Path, ["startLine"] = 3, ["endLine"] = 4 });
            }

            return hasResult
                ? Reply("Done.")
                : Call("parent-1", "delegate_to_reader", new Dictionary<string, object?> { ["task"] = $"Read lines 3 to 4 of {notice.Path} and report them." });
        });
        var access = new Shared.AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", permissions: [LariPermissions.ToolsExecute], cancellationToken: TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new Provider(client),
            toolRegistry: tools,
            runStore: new InMemoryRunStore(),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            toolExposurePolicy: new AllowAllPolicy());

        var events = await runtime.RunAsync(
            new AgentRunRequest(parent.Id, notice.Format()) { TenantId = "tenant-a", UserId = "user-a", SessionId = session },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, runEvent => runEvent.Type == AgentRunEventType.RunCompleted);
        var childResult = string.Concat(childRequests.SelectMany(request => request)
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>()).Select(result => result.Result?.ToString()));
        Assert.Contains("Row 00003", childResult, StringComparison.Ordinal);
        Assert.Contains("Row 00004", childResult, StringComparison.Ordinal);
        Assert.DoesNotContain("Row 00005", childResult, StringComparison.Ordinal);
        // The child never saw the parent's conversation: only its own task, which names the path.
        var childInput = string.Join("\n", childRequests[0].Select(message => message.Text));
        Assert.Contains(notice.Path!, childInput, StringComparison.Ordinal);
        Assert.DoesNotContain("LARGE USER MESSAGE", childInput, StringComparison.Ordinal);
        Assert.DoesNotContain(text[..5_000], childInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheWorkspaceSession_AnEmptySessionDoesNotSeeTheFile()
    {
        var session = Guid.NewGuid().ToString();
        var (notice, _) = await SaveAsync(session);
        var tools = new FileSystemTools(_root, new LocalAgentWorkspaceDirectory(_root));

        // The same context as a delegated child had before WorkspaceSessionId: no session of its own.
        var without = new ToolInvocationContext("c", "read_file", "{}", AgentRunId.Create(), "tenant-a") { UserId = "user-a" };
        var with = without with { WorkspaceSessionId = session };

        Assert.StartsWith("Error: File not found", await tools.ReadFileAsync(notice.Path!, 1, 2, TestContext.Current.CancellationToken, without).Text(), StringComparison.Ordinal);
        Assert.Contains("Row 00001", await tools.ReadFileAsync(notice.Path!, 1, 2, TestContext.Current.CancellationToken, with).Text(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChildOfAnotherUsersRun_CannotReachTheSavedMessage()
    {
        var session = Guid.NewGuid().ToString();
        var (notice, _) = await SaveAsync(session);
        var workspace = new LocalAgentWorkspaceDirectory(_root);
        var tools = new FileSystemTools(_root, workspace);

        // What a child of user-b's run would resolve: its own workspace session, never the one of user-a.
        var context = new ToolInvocationContext("c", "read_file", "{}", AgentRunId.Create(), "tenant-a")
        {
            UserId = "user-b",
            WorkspaceSessionId = session
        };
        var read = await tools.ReadFileAsync(notice.Path!, 1, 3, TestContext.Current.CancellationToken, context).Text();

        Assert.StartsWith("Error: File not found", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunPausedForApproval_KeepsTheReference_InTheRunAndInTheHistoryItResumesFrom()
    {
        var session = Guid.NewGuid().ToString();
        var (notice, text) = await SaveAsync(session);
        var message = notice.Format();
        var agent = AgentDefinitions.CreateDefault("Approver", "Needs approval.", tools:
        [
            new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true }
        ]);
        var chat = new InMemoryChatStore();
        var runStore = new InMemoryRunStore();
        var requests = new List<List<ChatMessage>>();
        var client = new Script((messages, _) =>
        {
            requests.Add(messages.ToList());
            return requests.Count == 1 ? Call("call-1", "SecretTool", new Dictionary<string, object?>()) : Reply("All done.");
        });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new Provider(client),
            toolInvoker: new OkInvoker(),
            runStore: runStore,
            sessionStore: chat,
            messageStore: chat);
        await chat.UpsertAsync(new ChatSession(Guid.Parse(session), string.Empty, DateTimeOffset.UtcNow, string.Empty), TestContext.Current.CancellationToken);

        var started = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, message) { TenantId = string.Empty, SessionId = session },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        await runtime.ApproveToolAsync(runId, string.Empty, "call-1", "approver", TestContext.Current.CancellationToken);
        await runtime.ResumeAsync(runId, string.Empty, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        var run = (await runStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Equal(message, run.Input);
        Assert.Equal(2, requests.Count);
        foreach (var request in requests)
        {
            var all = string.Join("\n", request.Select(item => item.Text));
            Assert.Contains("LARGE USER MESSAGE", all, StringComparison.Ordinal);
            Assert.DoesNotContain(text[..5_000], all, StringComparison.Ordinal);
        }

        var history = await chat.GetHistoryAsync(Guid.Parse(session), string.Empty, 50, TestContext.Current.CancellationToken);
        Assert.All(history.Where(item => item.Role == ChatRole.User), item => Assert.True((item.Content?.Length ?? 0) < 6_000));
    }

    // ---- one conversation moving between a model agent and an external CLI agent --------------------------------------

    private sealed class RecordingCliBackend : Lari.AI.Runtime.Agents.Execution.IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;

        public List<string> Inputs { get; } = [];

        public List<string[]> Histories { get; } = [];

        public async IAsyncEnumerable<string> ExecuteAsync(
            AgentExecutionContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Inputs.Add(context.Request.Input);
            Histories.Add(context.History.Select(message => message.Content ?? string.Empty).ToArray());
            await Task.Yield();
            yield return "cli answer";
        }
    }

    private sealed class Conversation
    {
        public required InMemoryAgentRuntime Runtime { get; init; }
        public required InMemoryChatStore Chat { get; init; }
        public required AgentDefinition Model { get; init; }
        public required AgentDefinition Cli { get; init; }
        public required RecordingCliBackend Backend { get; init; }
        public required List<List<ChatMessage>> ModelRequests { get; init; }
        public required string Session { get; init; }
        public required LocalLargeInputStore Store { get; init; }
    }

    private async Task<Conversation> StartConversationAsync()
    {
        var session = Guid.NewGuid().ToString();
        var workspace = new LocalAgentWorkspaceDirectory(_root);
        var store = new LocalLargeInputStore(workspace, new ChatInputOptions());
        var model = AgentDefinitions.CreateDefault("Reader", "Reads files.", tools: [new ToolDescriptor("read_file", "Read", [])]) with { TenantId = "tenant-a" };
        var cli = AgentDefinitions.CreateDefault("cli", "d") with { TenantId = "tenant-a", ExecutionKind = AgentExecutionKinds.Codex };
        var chat = new InMemoryChatStore();
        await chat.UpsertAsync(new ChatSession(Guid.Parse(session), "tenant-a", DateTimeOffset.UtcNow, "user-a"), TestContext.Current.CancellationToken);
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new FileSystemTools(_root, workspace), cancellationToken: TestContext.Current.CancellationToken);
        var modelRequests = new List<List<ChatMessage>>();
        var backend = new RecordingCliBackend();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([model, cli]),
            chatClientProvider: new Provider(new Script((messages, _) =>
            {
                modelRequests.Add(messages.ToList());
                return Reply("model answer");
            })),
            toolRegistry: tools,
            runStore: new InMemoryRunStore(),
            sessionStore: chat,
            messageStore: chat,
            toolExposurePolicy: new AllowAllPolicy(),
            executionBackends: [backend],
            largeInputStore: store);
        return new Conversation
        {
            Runtime = runtime, Chat = chat, Model = model, Cli = cli, Backend = backend, ModelRequests = modelRequests, Session = session, Store = store
        };
    }

    private static async Task SendAsync(Conversation conversation, AgentDefinition agent, string input)
    {
        var events = await conversation.Runtime.RunAsync(
            new AgentRunRequest(agent.Id, input) { TenantId = "tenant-a", UserId = "user-a", SessionId = conversation.Session },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Contains(events, runEvent => runEvent.Type == AgentRunEventType.RunCompleted);
    }

    private static string AllText(IEnumerable<ChatMessage> request) => string.Join("\n", request.Select(item => item.Text));

    [Fact]
    public async Task AModelTurn_ThenACliTurn_ThenAModelTurn_ShowsTheCliOnlyThePreview_AndTheModelThePathAgain()
    {
        var conversation = await StartConversationAsync();
        var (notice, _) = await SaveAsync(conversation.Session);

        await SendAsync(conversation, conversation.Model, notice.Format());
        await SendAsync(conversation, conversation.Cli, "and what do you make of it?");
        await SendAsync(conversation, conversation.Model, "one more question");

        // The CLI has no path into the saved file: the earlier long message reaches it as its preview.
        var cliHistory = string.Join("\n", Assert.Single(conversation.Backend.Histories));
        Assert.Contains("Delivery: PreviewOnly", cliHistory, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", cliHistory, StringComparison.Ordinal);
        Assert.DoesNotContain("Delivery: File", cliHistory, StringComparison.Ordinal);

        // The model agent that follows gets the path again.
        var last = AllText(conversation.ModelRequests[^1]);
        Assert.Contains("Delivery: File", last, StringComparison.Ordinal);
        Assert.Contains($"Path for read_file/find_in_file/grep_search/get_file_info: {notice.Path}", last, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT delivered", last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACliTurnWithAnAttachedFile_ThenAModelTurn_StoresTheCanonicalNotice_AndTheModelReadsThePath()
    {
        var conversation = await StartConversationAsync();
        var (notice, _) = await SaveAsync(conversation.Session);
        var sentToTheCli = (notice with { Delivery = LargeInputDelivery.CliAttachment }).Format();

        await SendAsync(conversation, conversation.Cli, sentToTheCli);

        // The CLI itself is handed the delivery its profile allows ...
        Assert.Contains("Delivery: CliAttachment", Assert.Single(conversation.Backend.Inputs), StringComparison.Ordinal);
        // ... while the history keeps the canonical notice, and records what this turn's agent got.
        var stored = (await conversation.Chat.GetHistoryAsync(Guid.Parse(conversation.Session), "tenant-a", 50, TestContext.Current.CancellationToken))
            .First(message => message.Role == ChatRole.User);
        Assert.Contains("Delivery: File", stored.Content, StringComparison.Ordinal);
        Assert.Contains(notice.Path!, stored.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("read-only file", stored.Content, StringComparison.Ordinal);
        Assert.Equal("CliAttachment", stored.Metadata[LargeInputNotice.DeliveryMetadataKey]);

        await SendAsync(conversation, conversation.Model, "can you read it?");

        var request = AllText(conversation.ModelRequests[^1]);
        Assert.Contains($"Path for read_file/find_in_file/grep_search/get_file_info: {notice.Path}", request, StringComparison.Ordinal);
        Assert.DoesNotContain("read-only file", request, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT delivered", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileTheRetentionRemoved_IsToldToBothKindsOfAgentAsExpired()
    {
        var conversation = await StartConversationAsync();
        var (notice, _) = await SaveAsync(conversation.Session);
        await SendAsync(conversation, conversation.Model, notice.Format());
        var saved = Directory.EnumerateFiles(_root, "message-*.txt", SearchOption.AllDirectories).Single();
        File.SetAttributes(saved, FileAttributes.Normal);
        File.Delete(saved);

        await SendAsync(conversation, conversation.Model, "what did the file say?");
        await SendAsync(conversation, conversation.Cli, "and you?");

        var modelRequest = AllText(conversation.ModelRequests[^1]);
        Assert.Contains("Delivery: Expired", modelRequest, StringComparison.Ordinal);
        Assert.Contains("no longer available", modelRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", modelRequest, StringComparison.Ordinal);
        var cliHistory = string.Join("\n", Assert.Single(conversation.Backend.Histories));
        Assert.Contains("Delivery: Expired", cliHistory, StringComparison.Ordinal);
    }

    private static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static ChatResponse Call(string id, string name, Dictionary<string, object?> arguments)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)])) { FinishReason = ChatFinishReason.ToolCalls };

    private sealed class Provider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;
        public IReadOnlyList<string> GetRegisteredClientNames() => [];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    private sealed class Script(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> script) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(script(messages.ToArray(), options));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = script(messages.ToArray(), options);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, response.Messages.SelectMany(message => message.Contents).ToList());
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class OkInvoker : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
    }

    private sealed class AllowAllPolicy : IToolExposurePolicy
    {
        public ValueTask<bool> CanExecuteToolAsync(ToolDescriptor descriptor, ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);

        public ValueTask<bool> CanRunAgentAsync(AgentDefinition agent, ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }
}
