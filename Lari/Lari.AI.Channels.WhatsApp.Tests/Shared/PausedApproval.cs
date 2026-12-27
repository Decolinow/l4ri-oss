using System.Runtime.CompilerServices;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Channels.TestShared;

/// <summary>A real in-memory runtime whose one tool needs approval, called by the router agent or by a specialist it delegates to.</summary>
internal sealed class PausedApproval
{
    private const string Tool = "SaveNote";

    private readonly CountingInvoker _invoker = new();
    private readonly Resumer _resumer;

    public PausedApproval(string tenantId, string channel, string account, string sender, bool delegated)
    {
        var descriptor = new ToolDescriptor(Tool, "Saves a note", []) { Risk = ToolRisk.Write, RequiresApproval = true };
        var specialist = AgentDefinitions.CreateDefault("Specialist", "Saves notes.", "System Prompt") with { Tools = [descriptor] };
        var router = delegated
            ? AgentDefinitions.CreateDefault("Router", "Delegates.", "System Prompt", delegationTargets: [specialist.Id])
            : specialist;
        RouterAgentId = router.Id.Value;
        var chat = new InMemoryChatStore();
        var bus = new InMemoryRunEventBus();
        Runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry(delegated ? [router, specialist] : [router]),
            chatClientProvider: new DefaultChatClientProvider(new ScriptedModel()),
            toolInvoker: _invoker,
            runStore: Runs,
            runEventBus: bus,
            sessionStore: chat,
            messageStore: chat);
        _resumer = new Resumer(Runtime);

        Links = new InMemoryChannelSenderLinkStore();
        Assert.True(Links.TryAddAsync(new ChannelSenderLink
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, Channel = channel, ChannelAccountId = account,
            SenderId = sender, UserId = "user-1", CreatedBy = "admin-1", CreatedAt = DateTimeOffset.UtcNow
        }).AsTask().GetAwaiter().GetResult());

        var options = new ChannelApprovalOptions { Enabled = true, Tenants = ["*"], Tools = [Tool] };
        options.ToolRisks[Tool] = ChannelApprovalRisk.Low;
        var prompts = new InMemoryChannelApprovalPromptStore();
        var registry = new Registry(descriptor);
        Coordinator = new ChannelApprovalCoordinator(
            options, prompts, Links, Runs, [new Renderer()], registry, new Access(), Sent, events: bus);
        var decisions = new ToolDecisionService(
            Runtime, Runs, _resumer, registry, new InMemorySecurityAuditStore(),
            observers: [new ChannelApprovalDecisionObserver(prompts, TimeProvider.System)]);
        Replies = new ChannelApprovalReplyHandler(options, Coordinator, prompts, Links, decisions);
        Options = options;
        Prompts = prompts;
    }

    public Guid RouterAgentId { get; }
    public InMemoryAgentRuntime Runtime { get; }
    public InMemoryRunStore Runs { get; } = new();
    public InMemoryChannelSenderLinkStore Links { get; }
    public ChannelApprovalOptions Options { get; }
    public IChannelApprovalPromptStore Prompts { get; }
    public ChannelApprovalCoordinator Coordinator { get; }
    public ChannelApprovalReplyHandler Replies { get; }
    public Outbound Sent { get; } = new();

    /// <summary>The origin each approved call was run with.</summary>
    public IReadOnlyList<InputOrigin> Invocations => _invoker.Origins;

    public Task ResumesAsync() => Task.WhenAll(_resumer.Tasks);

    public sealed class Outbound : IChannelOutboundSender
    {
        public List<OutboundChannelMessage> Messages { get; } = [];

        public Task<OutboundSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.FromResult(OutboundSendResult.Success($"out-{Messages.Count}"));
        }
    }

    private sealed class CountingInvoker : IToolInvoker
    {
        public List<InputOrigin> Origins { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Origins.Add(context.InputOrigin);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "saved"));
        }
    }

    private sealed class Resumer(InMemoryAgentRuntime runtime) : IDecidedRunResumer
    {
        public List<Task> Tasks { get; } = [];

        public void Resume(AgentRunId runId, string tenantId)
            => Tasks.Add(runtime.ResumeAsync(runId, tenantId).ToListAsync().AsTask());
    }

    private sealed class Renderer : IApprovalPromptRenderer
    {
        public string ToolName => Tool;
        public string? Render(string argumentsJson, System.Globalization.CultureInfo culture) => "Salvar a nota";
    }

    private sealed class Registry(ToolDescriptor descriptor) : IToolRegistry
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([descriptor]);

        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([descriptor]);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ToolDescriptor?>(name == descriptor.Name ? descriptor : null);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, string tenantId, CancellationToken cancellationToken = default)
            => GetDescriptorAsync(name, cancellationToken);
    }

    private sealed class Access : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(userId, tenantId, "u@example.test", "U", "u", [], [], [], []));
    }

    /// <summary>Delegates when it can, calls the tool once, then answers.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        private const string Delegate = "delegate_to_specialist";

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var offered = options?.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];
            var done = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .Select(result => result.CallId).ToHashSet(StringComparer.Ordinal);
            AIContent content = offered.Contains(Delegate) && !done.Contains("call-delegate")
                ? new FunctionCallContent("call-delegate", Delegate, new Dictionary<string, object?> { ["task"] = "Salve a nota." })
                : offered.Contains(Tool) && !done.Contains("call-save")
                    ? new FunctionCallContent("call-save", Tool)
                    : new TextContent("feito");
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
