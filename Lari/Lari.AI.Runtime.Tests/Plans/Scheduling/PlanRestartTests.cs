using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Plans.Scheduling;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Plans.Planning;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Scheduling;

/// <summary>A scripted plan survives a restart in the middle: the real executor and runtime over stores that outlive the process.</summary>
public sealed class PlanRestartTests
{
    private const string Tenant = "t1";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Value { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Value;
    }

    private sealed class Verifier : IPlanTaskVerifier
    {
        public ValueTask<PlanVerification> VerifyTaskAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanVerification(PlanVerdict.Satisfied, []));

        public ValueTask<PlanVerification> VerifyPlanAsync(WorkPlan plan, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanVerification(PlanVerdict.Satisfied, []));
    }

    // Answers every call; the call numbered `hangAt` never returns, as in a process that dies while running it.
    private sealed class Chat(int hangAt = 0) : IChatClient, IChatClientProvider
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public CancellationTokenSource Release { get; } = new();

        private async Task AnswerAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != hangAt) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Release.Token);
            await Task.Delay(Timeout.Infinite, linked.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await AnswerAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await AnswerAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => Release.Dispose();

        public IChatClient? GetClient(string? name = null) => this;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["default"];
    }

    private readonly InMemoryWorkPlanStore _plans = new();
    private readonly InMemoryRunStore _runs = new();
    private readonly InMemoryAgentRunEventStore _events = new();
    private readonly PlanSchedulingOptions _options = new();

    private PlanScheduler Process(Chat chat, Clock clock)
    {
        var agents = PlanTestKit.Agents();
        var services = new ServiceCollection()
            .AddSingleton<IRunStore>(_runs)
            .AddSingleton<IAgentRunEventStore>(_events)
            .AddSingleton<IAgentRegistry>(agents)
            .AddSingleton<IAgentRuntime>(new InMemoryAgentRuntime(
                agentRegistry: agents, chatClientProvider: chat, runStore: _runs, runEventStore: _events,
                runEventBus: new InMemoryRunEventBus(), workPlans: _plans))
            .BuildServiceProvider();
        return new PlanScheduler(_plans, new RuntimePlanRunExecutor(services, _options, clock), _options, clock, new Verifier());
    }

    private static async Task SweepUntilAsync(PlanScheduler scheduler, Func<Task<bool>> done)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await done()) return;
            await scheduler.RunOnceAsync(TestContext.Current.CancellationToken);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Fail("The plan did not get there.");
    }

    [Fact]
    public async Task Six_task_plan_finishes_after_a_restart_in_the_middle_without_repeating_finished_work()
    {
        var clock = new Clock();
        string[] ids = ["a", "b", "c", "d", "e", "f"];
        var tasks = ids.Select((id, i) => new PlanTask(id, id, "do " + id, PlanAssignee.Agent(PlanTestKit.Writer))
        {
            DependsOn = i == 0 ? [] : [ids[i - 1]],
            DoneWhen = [DoneCheck.Human("looks right")]
        }).ToArray();
        var draft = new WorkPlan(WorkPlan.NewId(), Tenant, "u1", "p", "goal", PlanTestKit.Writer, clock.Value) { Tasks = tasks };
        var plan = await _plans.CreateAsync(draft.Submit(requiresApproval: false, clock.Value), TestContext.Current.CancellationToken);
        async Task<WorkPlan> ReadAsync() => (await _plans.GetAsync(Tenant, plan.Id, TestContext.Current.CancellationToken))!;

        // The first process dies while the model call of the third task is open: it neither ends the run nor beats again.
        using var before = new Chat(hangAt: 3);
        using var first = Process(before, clock);
        await SweepUntilAsync(first, () => Task.FromResult(before.Calls == 3));

        var later = new Clock { Value = clock.Value + _options.LostRunAfter + TimeSpan.FromMinutes(1) };
        using var after = new Chat();
        using var second = Process(after, later);
        await second.RunOnceAsync(TestContext.Current.CancellationToken);
        later.Value += TimeSpan.FromMinutes(1);
        await SweepUntilAsync(second, async () => (await ReadAsync()).Status == WorkPlanStatus.Completed);

        var finished = await ReadAsync();
        Assert.Equal(4, after.Calls);
        // The run the first process left behind is ended, not left running.
        var lost = finished.FindTask("c")!.Attempts[^1].RunIds[0];
        Assert.Equal(AgentRunState.Failed, (await _runs.GetAsync(new AgentRunId(lost), Tenant, TestContext.Current.CancellationToken))!.State);
        foreach (var task in finished.Tasks)
        {
            Assert.Equal(task.Id == "c" ? 2 : 1, task.Attempts.Sum(a => a.RunIds.Count));
            Assert.Single(task.Attempts);
        }

        await before.Release.CancelAsync();
    }
}
