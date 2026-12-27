using System.Text.Json;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.LongTask;

/// <summary>What the sample observed.</summary>
/// <param name="StatusBeforeApproval">The plan status after planning.</param>
/// <param name="Status">The final plan status.</param>
/// <param name="ModelCallsBeforeRestart">Assignee model calls of the first process.</param>
/// <param name="ModelCallsAfterRestart">Assignee model calls of the second process.</param>
/// <param name="RunsPerTask">Runs started per task, by task id.</param>
/// <param name="AttemptsPerTask">Attempts used per task, by task id.</param>
public sealed record LongTaskReport(
    string StatusBeforeApproval,
    string Status,
    int ModelCallsBeforeRestart,
    int ModelCallsAfterRestart,
    IReadOnlyDictionary<string, int> RunsPerTask,
    IReadOnlyDictionary<string, int> AttemptsPerTask);

/// <summary>
/// Plans a three task job, approves it, "kills" the process during the second task and finishes it in a new one. It has no real mode:
/// the planner, the assignee and the reviewer are scripted.
/// </summary>
public static class LongTaskApp
{
    private const string User = "sample-user";

    // Counts the calls of one process; the call numbered `hangAt` never returns, as in a process that dies while running it.
    private sealed class Worker(IChatClient inner, int hangAt = 0) : DelegatingChatClient(inner)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public CancellationTokenSource Release { get; } = new();

        private async Task GateAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != hangAt) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Release.Token);
            await Task.Delay(Timeout.Infinite, linked.Token);
        }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await GateAsync(cancellationToken);
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await GateAsync(cancellationToken);
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }
        }
    }

    /// <summary>Runs the sample and returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("a long task as a work plan that survives a restart", SampleMode.Offline);
        if (mode.IsReal)
        {
            console.Line("This sample has no real mode; it runs offline.");
        }

        var report = await RunScenarioAsync(console, cancellationToken);
        console.Result("report", report);
        console.WriteResults();
        return report.Status == nameof(WorkPlanStatus.Completed) ? 0 : 1;
    }

    /// <summary>Runs the scenario.</summary>
    public static async Task<LongTaskReport> RunScenarioAsync(SampleConsole console, CancellationToken cancellationToken)
    {
        var host = new LongTaskHost();
        var clock = new SampleClock();

        console.Step("Plan the goal");
        var planner = new ScriptedChatClient("scripted-planner").Then(ScriptStep.Text(PlanJson(host.Writer.Id.Value)));
        var plan = await host.Planner(planner).CreatePlanAsync(
            new PlanRequest(SampleHostDefaults.TenantId, User, "Publish an article about our coffee."), cancellationToken);
        var beforeApproval = plan.Status.ToString();
        console.Line($"{plan.Tasks.Count} tasks, status {beforeApproval}");

        async Task<WorkPlan> ReadAsync()
            => (await host.Plans.GetAsync(plan.TenantId, plan.Id, cancellationToken))!;

        console.Step("Approve the version that was reviewed");
        plan = await host.Plans.TryUpdateAsync(plan.Approve(User, plan.Version, clock.GetUtcNow()), plan.Version, cancellationToken)
            ?? throw new InvalidOperationException("The plan changed while it was being approved.");
        console.Line($"Status {plan.Status}");

        console.Step("The first process dies during the second task");
        using var before = new Worker(Scripted("Coffee facts: grown high, roasted weekly."), hangAt: 2);
        using var first = host.StartProcess(before, Reviewer(), clock);
        await LongTaskHost.SweepUntilAsync(first, () => Task.FromResult(before.Calls == 2), cancellationToken);
        Print(console, "tasksAtRestart", await ReadAsync());

        console.Step("A new process goes on from the stored plan");
        clock.Advance(TimeSpan.FromMinutes(6));
        using var after = new Worker(Scripted("Fresh coffee, roasted this week. Order today."));
        using var second = host.StartProcess(after, Reviewer(), clock);
        await second.RunOnceAsync(cancellationToken);
        // Past the retry wait of the lost run.
        clock.Advance(TimeSpan.FromMinutes(1));
        await LongTaskHost.SweepUntilAsync(second, async () => (await ReadAsync()).IsTerminal, cancellationToken);
        var finished = await ReadAsync();
        Print(console, "tasksAtEnd", finished);
        console.Line($"Plan {finished.Status}");
        await before.Release.CancelAsync();

        return new LongTaskReport(
            beforeApproval,
            finished.Status.ToString(),
            before.Calls,
            after.Calls,
            finished.Tasks.ToDictionary(t => t.Id, t => t.Attempts.Sum(a => a.RunIds.Count)),
            finished.Tasks.ToDictionary(t => t.Id, t => t.Attempts.Count));
    }

    private static void Print(SampleConsole console, string key, WorkPlan plan)
        => console.Table(key, ["task", "status", "runs"], plan.Tasks
            .Select(t => (IReadOnlyList<string>)[t.Title, t.Status.ToString(), t.Attempts.Sum(a => a.RunIds.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)])
            .ToList());

    private static ScriptedChatClient Scripted(string answer) => new ScriptedChatClient().WhenRequest(_ => ScriptStep.Text(answer));

    private static ScriptedChatClient Reviewer()
        => new ScriptedChatClient("scripted-reviewer").WhenRequest(_ => ScriptStep.Text(
            """{"scores":[{"criterion":1,"score":9,"reason":"Meets it."}]}"""));

    private static string PlanJson(Guid writer)
    {
        object Criterion(string description) => new { name = "Result", description };
        object Task(string id, string title, string[] dependsOn) => new
        {
            id,
            title,
            instructions = title + " for the coffee article.",
            dependsOn,
            assignee = new { kind = "agent", agentId = writer.ToString(), role = "" },
            doneWhen = new[] { new { kind = "rubric", description = title + " is done", criteria = new[] { Criterion("Complete and clear.") } } },
            estimatedUsd = 0.5m
        };

        return JsonSerializer.Serialize(new
        {
            title = "Coffee article",
            tasks = new[] { Task("t1", "Research", []), Task("t2", "Draft", ["t1"]), Task("t3", "Review", ["t2"]) },
            outcome = new[] { Criterion("The article can be published.") }
        });
    }
}
