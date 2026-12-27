using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Plans.Planning;
using Lari.AI.Runtime.Plans.Scheduling;
using Lari.AI.Runtime.Plans.Verification;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.LongTask;

/// <summary>A clock the sample moves forward, so it does not wait minutes for a lost run to be noticed.</summary>
public sealed class SampleClock : TimeProvider
{
    private TimeSpan _ahead;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + _ahead;

    /// <summary>Moves the clock forward.</summary>
    public void Advance(TimeSpan by) => _ahead += by;
}

/// <summary>
/// What a database keeps: plans, settings, runs, events and agents. It outlives a "process" (<see cref="StartProcess"/>), which is the
/// runtime and the scheduler built over it.
/// </summary>
public sealed class LongTaskHost
{
    private sealed class Owner : IAgentAccessPolicy
    {
        public ValueTask<bool> CanRunAsync(AgentDefinition agent, string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }

    private readonly InMemoryRunStore _runs = new();
    private readonly InMemoryAgentRunEventStore _events = new();
    private readonly InMemoryPlanSettingsStore _settings = new();

    /// <summary>Creates the stores with the one agent that does the tasks.</summary>
    public LongTaskHost()
    {
        Writer = AgentDefinitions.CreateDefault(
            name: "writer", description: "Researches and writes texts.", systemPrompt: "Do the task and report the result.", tools: [],
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: SampleHostDefaults.TenantId);
        Agents = new InMemoryAgentRegistry([Writer]);
        // The sample shows the approval step, so every plan waits for it.
        _settings.TrySaveAsync(
            new PlanSettings(SampleHostDefaults.TenantId, new PlanLimits(), PlanApprovalMode.Always), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The assignee.</summary>
    public AgentDefinition Writer { get; }

    /// <summary>The agents of the tenant.</summary>
    public InMemoryAgentRegistry Agents { get; }

    /// <summary>The plans; durable hosts use the MongoDB or PostgreSQL store.</summary>
    public InMemoryWorkPlanStore Plans { get; } = new();

    /// <summary>The planner of the plans, on <paramref name="model"/>.</summary>
    public IPlanPlanner Planner(IChatClient model)
        => new ModelPlanPlanner(Plans, _settings, new ScriptedChatClientProvider(model), Agents, new Owner());

    /// <summary>One process: the runtime and a scheduler over the stored state.</summary>
    public PlanScheduler StartProcess(IChatClient worker, IChatClient reviewer, TimeProvider clock)
    {
        var options = new PlanSchedulingOptions();
        var services = new ServiceCollection()
            .AddSingleton<IRunStore>(_runs)
            .AddSingleton<IAgentRunEventStore>(_events)
            .AddSingleton<IAgentRegistry>(Agents)
            .AddSingleton<IAgentRuntime>(new InMemoryAgentRuntime(
                agentRegistry: Agents, chatClientProvider: new ScriptedChatClientProvider(worker), runStore: _runs, runEventStore: _events,
                runEventBus: new InMemoryRunEventBus(), workPlans: Plans))
            .BuildServiceProvider();
        return new PlanScheduler(Plans, new RuntimePlanRunExecutor(services, options, clock), options, clock,
            new PlanTaskVerifier(new ScriptedChatClientProvider(reviewer)));
    }

    /// <summary>Sweeps until <paramref name="done"/> answers true; a hosted scheduler does this on a timer.</summary>
    public static async Task SweepUntilAsync(PlanScheduler scheduler, Func<Task<bool>> done, CancellationToken cancellationToken)
    {
        for (var sweep = 0; sweep < 1000; sweep++)
        {
            if (await done()) return;
            await scheduler.RunOnceAsync(cancellationToken);
            await Task.Delay(20, cancellationToken);
        }

        throw new TimeoutException("The plan did not get there.");
    }
}
