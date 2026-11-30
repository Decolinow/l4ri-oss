using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.ResilientRuns;

/// <summary>Counts how many times a tool really ran, across both nodes.</summary>
public sealed class ToolCounter
{
    private int _issued;
    private int _pings;

    /// <summary>Times <c>issue_report</c> (the tool that needs an approval) ran.</summary>
    public int Issued => Volatile.Read(ref _issued);

    /// <summary>Times <c>ping_probe</c> ran.</summary>
    public int Pings => Volatile.Read(ref _pings);

    internal void Issue() => Interlocked.Increment(ref _issued);

    internal void Ping() => Interlocked.Increment(ref _pings);
}

internal sealed class ResilientTools(ToolCounter counter)
{
    [Description("Issues the report. It changes state, so it needs an approval.")]
    [LariTool("issue_report", RequiresApproval = true)]
    public string IssueReport()
    {
        counter.Issue();
        return "Report issued.";
    }

    [Description("A harmless probe.")]
    [ToolName("ping_probe")]
    public string PingProbe()
    {
        counter.Ping();
        return "pong";
    }
}

/// <summary>One node: a complete in-process host over the shared layer, with its own decorators and orchestrator.</summary>
public sealed class Node(string name, NodeProbe probe, ServiceProvider services, AbandonedRunRecoveryService recovery) : IAsyncDisposable
{
    /// <summary>The node name.</summary>
    public string Name { get; } = name;

    /// <summary>What this node did to the shared layer.</summary>
    public NodeProbe Probe { get; } = probe;

    /// <summary>The node's container.</summary>
    public ServiceProvider Services { get; } = services;

    /// <summary>The abandoned-run recovery service of this node. Its sweep is called directly; no timer runs.</summary>
    public AbandonedRunRecoveryService Recovery { get; } = recovery;

    /// <summary>The node's runtime (approval decisions go through it).</summary>
    public IAgentRuntime Runtime => Services.GetRequiredService<IAgentRuntime>();

    /// <summary>Processes a run under the lease, as a worker that was told to run it does.</summary>
    public IAsyncEnumerable<AgentRunEvent> ProcessAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken) =>
        Services.GetRequiredService<IAgentRunOrchestrator>().ProcessRunAsync(runId, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

/// <summary>Two nodes over one shared layer, with the scripted model, the gates and the tools they share.</summary>
public sealed class Cluster : IAsyncDisposable
{
    /// <summary>The renewal interval of the lease, scaled down from half the 5 minute lease.</summary>
    public static readonly TimeSpan RenewalInterval = TimeSpan.FromMilliseconds(40);

    /// <summary>The poll interval of the cancellation watcher, scaled down from 2 seconds.</summary>
    public static readonly TimeSpan CancellationPollInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>The lease duration the orchestrator uses (a constant of the library, not an option).</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    private Cluster(SharedLayer shared, PublishLog log, GatedChatClient chat, ToolCounter tools, Node a, Node b)
    {
        Shared = shared;
        Log = log;
        Chat = chat;
        Tools = tools;
        A = a;
        B = b;
    }

    /// <summary>The shared layer.</summary>
    public SharedLayer Shared { get; }

    /// <summary>Every event published by any node, in order.</summary>
    public PublishLog Log { get; }

    /// <summary>The gated scripted model both nodes use.</summary>
    public GatedChatClient Chat { get; }

    /// <summary>The tool execution counter.</summary>
    public ToolCounter Tools { get; }

    /// <summary>The first node.</summary>
    public Node A { get; }

    /// <summary>The second node.</summary>
    public Node B { get; }

    /// <summary>The tenant the agents and runs use.</summary>
    public const string Tenant = SampleHostDefaults.TenantId;

    /// <summary>Builds both nodes over <paramref name="shared"/> and registers the tools and the agents.</summary>
    public static async Task<Cluster> CreateAsync(SharedLayer shared)
    {
        var log = new PublishLog();
        var scripted = new ScriptedChatClient();
        ScriptModel(scripted);
        var chat = new GatedChatClient(scripted);
        var counter = new ToolCounter();

        var a = BuildNode("node-a", shared, log, chat);
        var b = BuildNode("node-b", shared, log, chat);

        await a.Services.EnableSampleModulesAsync(Tenant).ConfigureAwait(false);
        await shared.Tools.RegisterAsync(new ResilientTools(counter)).ConfigureAwait(false);
        var cluster = new Cluster(shared, log, chat, counter, a, b);
        await cluster.RegisterAgentsAsync().ConfigureAwait(false);
        return cluster;
    }

    /// <summary>The agents by name (registered once, in the shared registry).</summary>
    public IReadOnlyDictionary<string, AgentDefinition> Agents { get; private set; } = new Dictionary<string, AgentDefinition>();

    /// <summary>Stores a run shell in the shared store, as the API does before it dispatches the run to a worker.</summary>
    public async Task<AgentRunId> CreateRunAsync(string agent, string input, CancellationToken cancellationToken)
    {
        var definition = Agents[agent];
        var runId = AgentRunId.Create();
        await Shared.Runs.CreateAsync(
            new AgentRun(runId, definition.Id, definition.VersionId, AgentRunState.Created, input, Tenant, DateTimeOffset.UtcNow)
            {
                // The shell the API would store: the runtime only names a run it creates itself.
                AgentName = RunLabels.ClipAgentName(definition.Name),
                InputPreview = RunLabels.InputPreviewOf(input)
            },
            cancellationToken).ConfigureAwait(false);
        return runId;
    }

    private async Task RegisterAgentsAsync()
    {
        var registry = A.Services.GetRequiredService<IMutableAgentRegistry>();
        var tools = await Shared.Tools.ListAsync(ToolQuery.All).ConfigureAwait(false);
        var issue = tools.First(tool => tool.Name == "issue_report");
        var ping = tools.First(tool => tool.Name == "ping_probe");
        var agents = new Dictionary<string, AgentDefinition>(StringComparer.Ordinal);

        async Task Add(string name, string marker, params ToolDescriptor[] agentTools)
        {
            var agent = AgentDefinitions.CreateDefault(
                name, $"{name} of the resilient runs example.", marker + " Answer briefly.", tools: agentTools,
                chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: Tenant);
            await registry.RegisterAsync(agent).ConfigureAwait(false);
            agents[name] = agent;
        }

        await Add("quick", "ROLE=quick").ConfigureAwait(false);
        await Add("held-lease", "ROLE=held GATE=lease").ConfigureAwait(false);
        await Add("held-cancel", "ROLE=held GATE=cancel").ConfigureAwait(false);
        await Add("held-abandon", "ROLE=held GATE=abandon").ConfigureAwait(false);
        await Add("approver", "ROLE=approver", issue).ConfigureAwait(false);
        await Add("fault-tool", "ROLE=fault-tool", ping).ConfigureAwait(false);
        await Add("fault-model", "ROLE=fault-model").ConfigureAwait(false);
        Agents = agents;
    }

    private static void ScriptModel(ScriptedChatClient chat) => chat.WhenRequest(request =>
    {
        if (request.Contains("ROLE=approver"))
        {
            return request.LastToolResultText.Length == 0
                ? ScriptStep.ToolCall("issue_report", callId: "approval-call-1")
                : ScriptStep.Text("The report was issued.");
        }

        if (request.Contains("ROLE=fault-tool"))
        {
            return request.LastToolResultText.Length == 0
                ? ScriptStep.ToolCall("ping_probe", callId: "ping-call-1")
                : ScriptStep.Text("Probe answered.");
        }

        if (request.Contains("ROLE=fault-model"))
        {
            throw new InvalidOperationException("injected failure: the model stream threw");
        }

        if (request.Contains("ROLE=held"))
        {
            return ScriptStep.Text("Finished after the gate.");
        }

        return request.Contains("ROLE=quick") ? ScriptStep.Text("Done.") : null;
    });

    private static Node BuildNode(string name, SharedLayer shared, PublishLog log, IChatClient chat)
    {
        var probe = new NodeProbe(name, log);
        var services = new ServiceCollection();
        // Everything the nodes share is registered first, so the sample host keeps it (its registrations use TryAdd).
        services.AddSingleton(shared.Agents);
        services.AddSingleton(shared.Tools);
        services.AddSingleton(shared.Modules);
        services.AddSingleton<IRunStore>(new NodeRunStore(shared.Runs, probe));
        services.AddSingleton<IRunEventBus>(new NodeRunEventBus(shared.Bus, probe));
        services.AddSingleton<IRunCheckpointStore>(new NodeCheckpointStore(shared.Checkpoints, probe));
        // One ownership registry per node, as there is one per process in a real deployment: the registry is local to the
        // process, and two nodes in one process would otherwise see each other's ownerships.
        services.AddSingleton(new RunOwnershipRegistry());
        services.AddSingleton(shared.Cancellation);
        services.AddSingleton(shared.Steps);
        services.AddSingleton<IDistributedLockService>(new NodeLockService(shared.Locks, probe));
        // The same orchestrator as AddLariDistributedRunOrchestration registers, with the intervals scaled down (they are
        // constructor arguments, not options). The extension call below then adds the continuation dispatcher and the
        // recovery worker, and keeps this registration.
        services.AddSingleton<IAgentRunOrchestrator>(provider => new DistributedAgentRunOrchestrator(
            provider.GetRequiredService<IAgentRuntime>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IDistributedLockService>(),
            provider.GetRequiredService<ILogger<DistributedAgentRunOrchestrator>>(),
            Cluster.RenewalInterval,
            provider.GetRequiredService<IRunCheckpointStore>(),
            provider.GetRequiredService<IRunCancellationStore>(),
            Cluster.CancellationPollInterval,
            eventBus: provider.GetRequiredService<IRunEventBus>(),
            ownerships: provider.GetRequiredService<RunOwnershipRegistry>()));
        services.AddLariDistributedRunOrchestration();
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat });

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var recovery = new AbandonedRunRecoveryService(
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IDistributedLockService>(),
            provider.GetRequiredService<IRunEventBus>(),
            provider.GetRequiredService<ILogger<AbandonedRunRecoveryService>>(),
            staleAfter: LeaseDuration,
            timeProvider: shared.Clock);
        return new Node(name, probe, provider, recovery);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await A.DisposeAsync().ConfigureAwait(false);
        await B.DisposeAsync().ConfigureAwait(false);
        await Shared.DisposeAsync().ConfigureAwait(false);
    }
}
