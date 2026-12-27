using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Reflection;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed partial class SelfDelegationTests
{
    private sealed class Lookups
    {
        public int Count;

        [LariTool("lookup", Risk = ToolRisk.ReadOnly)]
        [System.ComponentModel.Description("Looks something up.")]
        public string Lookup(string key)
        {
            Interlocked.Increment(ref Count);
            return $"value of {key}";
        }
    }

    private sealed class Script(Func<List<ChatMessage>, ChatOptions?, ChatMessage> next) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(next(messages.ToList(), options)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var message = next(messages.ToList(), options);
            yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ChatMessage Call(string callId, string name, params (string Key, object? Value)[] arguments)
        => new(ChatRole.Assistant, [new FunctionCallContent(callId, name, arguments.ToDictionary(a => a.Key, a => a.Value))]);

    private static ChatMessage Say(string text) => new(ChatRole.Assistant, text);

    private static string? Result(List<ChatMessage> messages, string callId)
        => messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault(r => r.CallId == callId)?.Result?.ToString();

    private static string[] Offered(ChatOptions? options) => options?.Tools?.Select(tool => tool.Name).ToArray() ?? [];

    [Fact]
    public async Task AChildStoppedAtItsLimit_IsContinuedWithoutRunningItsToolsAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var lookups = new Lookups();
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(lookups, cancellationToken: ct);
        var descriptors = await tools.ListAsync(ToolQuery.All, ct);
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "You read.", tools: [.. descriptors]) with
        {
            AllowSelfDelegation = true,
            AllowDelegationContinuation = true,
            MaxToolCalls = 1
        };
        var copyTools = new List<string[]>();
        var client = new Script((messages, options) =>
        {
            var first = messages.First(m => m.Role == ChatRole.User).Text;
            if (first == "go")
            {
                if (Result(messages, "delegate") is not { } delegated)
                {
                    return Call("delegate", "delegate_to_self", ("task", "read both"));
                }

                return Result(messages, "continue") is null
                    ? Call("continue", "continue_delegation", ("childRunId", ChildId().Match(delegated).Groups[1].Value), ("message", "finish"))
                    : Say("done: " + Result(messages, "continue"));
            }

            copyTools.Add(Offered(options));
            if (messages.Last().Text.StartsWith("Follow-up", StringComparison.Ordinal))
            {
                return Say($"continued with {Result(messages, "a")}");
            }

            return Result(messages, "a") is null
                ? Call("a", "lookup", ("key", "one"))
                : options?.ToolMode == ChatToolMode.None ? Say("partial") : Call("b", "lookup", ("key", "two"));
        });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client),
            toolRegistry: tools,
            toolInvoker: new ReflectionToolInvoker(tools));

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty }, ct).ToListAsync(ct);

        Assert.Equal(1, lookups.Count);
        var root = events[0].RunId;
        var completed = events.Where(e => e.Type == AgentRunEventType.DelegationCompleted && e.RunId == root && e.SourceRunId is null).ToList();
        Assert.Equal(2, completed.Count);
        var firstChild = Property(completed[0], "childRunId");
        Assert.Equal("Capped", Property(completed[0], "status"));
        Assert.Equal("Completed", Property(completed[1], "status"));
        Assert.Equal(firstChild, Property(completed[1], "continuesRunId"));
        Assert.Contains(events, e => e.RunId == root && e.Type == AgentRunEventType.OutputDeltaProduced
            && e.Message.Contains("value of one", StringComparison.Ordinal));
        // A copy is not offered another copy of itself.
        Assert.All(copyTools, names => Assert.DoesNotContain("delegate_to_self", names));
    }

    [Fact]
    public async Task ACopyOfADraftUnderTestRunsTheDraft()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new InMemoryAgentRegistry();
        var drafts = new AgentDraftStore();
        var saved = AgentDefinitions.CreateDefault("Reader", "Reads.", "Saved rules.") with { AllowSelfDelegation = true };
        inner.Register(saved);
        var draft = saved with { VersionId = AgentDraftVersions.Create(), SystemPrompt = "Draft rules." };
        drafts.Add("t", "u", draft);
        string? copyPrompt = null;
        var client = new Script((messages, options) =>
        {
            if (messages.First(m => m.Role == ChatRole.User).Text == "go")
            {
                return Result(messages, "delegate") is null
                    ? Call("delegate", "delegate_to_self", ("task", "part"))
                    : Say("done");
            }

            copyPrompt = string.Join('\n', messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text)) + options?.Instructions;
            return Say("copied");
        });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new AgentOverlayRegistry(inner, new InMemoryAgentOverrideStore(), drafts),
            chatClientProvider: new DefaultChatClientProvider(client));

        await runtime.RunAsync(new AgentRunRequest(saved.Id, "go") { TenantId = "t", UserId = "u", VersionId = draft.VersionId }, ct)
            .ToListAsync(ct);

        Assert.Contains("Draft rules.", copyPrompt);
        Assert.DoesNotContain("Saved rules.", copyPrompt);
    }

    [Fact]
    public async Task WithoutTheOptIn_NeitherFunctionIsOffered()
    {
        var ct = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "You read.");
        string[] offered = [];
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(new Script((_, options) =>
            {
                offered = Offered(options);
                return Say("ok");
            })));

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty }, ct).ToListAsync(ct);

        Assert.DoesNotContain("delegate_to_self", offered);
        Assert.DoesNotContain("continue_delegation", offered);
    }

    [Fact]
    public async Task AModelThatIsNotAllowed_IsRefused_AndAnUnknownChildCannotBeContinued()
    {
        var ct = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "You read.") with { AllowSelfDelegation = true, AllowDelegationContinuation = true };
        var results = new List<string?>();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(new Script((messages, _) =>
            {
                if (Result(messages, "model") is null)
                {
                    return Call("model", "delegate_to_self", ("task", "t"), ("model", "expensive"));
                }

                if (Result(messages, "unknown") is null)
                {
                    return Call("unknown", "continue_delegation", ("childRunId", Guid.NewGuid().ToString()), ("message", "m"));
                }

                results.Add(Result(messages, "model"));
                results.Add(Result(messages, "unknown"));
                return Say("ok");
            })));

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty }, ct).ToListAsync(ct);

        Assert.Contains("is not allowed", results[0]);
        Assert.Contains("not a child of this run", results[1]);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
    }

    private static string? Property(AgentRunEvent evt, string name)
        => System.Text.Json.JsonSerializer.SerializeToElement(evt.Data).GetProperty(name).ToString();

    [GeneratedRegex(@"childRunId: ([0-9a-fA-F-]{36})")]
    private static partial Regex ChildId();
}
