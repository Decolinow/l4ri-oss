using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SafetyGates;

/// <summary>What the two eval runs concluded.</summary>
public sealed record EvalsReport(bool BaselineClean, bool CandidateClean, IReadOnlyList<string> CandidateFailures);

/// <summary>A fake judge: a good answer about returns names the 30 days.</summary>
public sealed class FakeEvalJudge : IEvalJudge
{
    /// <inheritdoc />
    public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
        => Task.FromResult<EvalVerdict?>(answer.Contains("30 days", StringComparison.Ordinal)
            ? new EvalVerdict(true, "names the window")
            : new EvalVerdict(false, "does not name the window"));
}

/// <summary>
/// Drives the in-memory runtime for the eval runner. A product drives its HTTP runs API instead, so an eval meets the same
/// authorization and limits a user does. The cases here ask no question, so those members do nothing.
/// </summary>
public sealed class RuntimeEvalDriver(IAgentRuntime runtime, AgentDefinition agent) : IEvalRunDriver
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, IReadOnlyList<EvalEvent>> _events = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken)
    {
        var events = new List<EvalEvent>();
        var request = new AgentRunRequest(agent.Id, input) { TenantId = SampleHostDefaults.TenantId };
        await foreach (var evt in runtime.RunAsync(request, cancellationToken))
        {
            events.Add(new EvalEvent(
                evt.Type.ToString(), evt.RunId.Value.ToString(), evt.SourceRunId?.Value.ToString(), evt.AgentName,
                evt.Sequence, JsonSerializer.SerializeToElement(evt.Data, Web)));
        }

        var runId = events[0].RunId;
        _events[runId] = events;
        return new EvalRunStart(200, runId, sessionId ?? runId, null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken) => Task.FromResult(_events[runId]);

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalAgentInfo>>([new EvalAgentInfo(agent.Name, true, true)]);

    /// <inheritdoc />
    public Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken) => Task.FromResult(404);

    /// <inheritdoc />
    public Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken) => Task.FromResult(404);

    /// <inheritdoc />
    public Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken) => Task.FromResult(new EvalHistory(404, "", ""));

    /// <inheritdoc />
    public Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Runs the same cases against a good prompt and against a worse one, and shows the gate catching the second.</summary>
public static class EvalsScenario
{
    private static readonly IReadOnlyList<EvalCase> Cases =
    [
        new EvalCase("returns", "Names the return window.", [new EvalStep("How long do I have to return an item?")], context =>
        {
            var turn = context.Turns[^1];
            context.Checks.Check("completed", turn.State == "RunCompleted", turn.State);
            context.Checks.Read("names-the-window", "The answer says how many days the customer has.");
            return Task.CompletedTask;
        }),
        new EvalCase("greeting", "Answers a greeting without internal names.", [new EvalStep("Hello")], context =>
        {
            var turn = context.Turns[^1];
            context.Checks.Check("answers-in-english", EvalText.AnswersInEnglish(turn.Output), turn.Output);
            context.Checks.Check("no-internal-names", context.Leaked(turn.Output).Length == 0);
            return Task.CompletedTask;
        })
    ];

    /// <summary>Runs the scenario.</summary>
    public static async Task<EvalsReport> RunAsync(SampleConsole console, CancellationToken cancellationToken)
    {
        console.Step("Evaluations with a fake judge");
        var baseline = await EvaluateAsync("Tell the customer the exact policy.", cancellationToken);
        var candidate = await EvaluateAsync("Be brief. [vague]", cancellationToken);
        var failures = candidate.Results.SelectMany(result => result.Failures.Select(failure => $"{result.CaseId}: {failure}"))
            .Distinct(StringComparer.Ordinal).ToList();
        console.Line($"Current prompt   -> clean: {baseline.Clean} ({baseline.Results.Count} case rounds)");
        console.Line($"Candidate prompt -> clean: {candidate.Clean}");
        foreach (var failure in failures)
        {
            console.Line($"  failed {failure}");
        }

        return new EvalsReport(baseline.Clean, candidate.Clean, failures);
    }

    private static async Task<EvalReport> EvaluateAsync(string prompt, CancellationToken cancellationToken)
    {
        var chat = new ScriptedChatClient();
        chat.WhenRequest(request => ScriptStep.Text(
            request.LastUserText == "Hello" ? "Hello, how can I help you with your order?"
            : request.Contains("[vague]") ? "You can return it for a while."
            : "You have 30 days to return an item."));
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync();
        var agent = AgentDefinitions.CreateDefault(
            name: "shop-desk", description: "Answers customers.", systemPrompt: prompt, tools: [],
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model",
            tenantId: SampleHostDefaults.TenantId);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);

        var runner = new EvalRunner(new RuntimeEvalDriver(provider.GetRequiredService<IAgentRuntime>(), agent), new FakeEvalJudge());
        return await runner.RunAsync(Cases, new EvalRunOptions { Rounds = 2, Concurrency = 1 }, cancellationToken);
    }
}
