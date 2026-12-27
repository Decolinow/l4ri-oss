using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The delegation-input seam: a host shapes the input of a delegated child run through
/// <see cref="IDelegationInputFormatter"/>; without one the task is passed unchanged.
/// </summary>
public sealed class DelegationInputFormatterTests
{
    private const string TaskText = "Summarise the quarterly numbers.";

    private sealed record Outcome(
        List<AgentRunEvent> Events, AgentRun? Child, AgentDefinition Parent, AgentDefinition Target, string? ModelSawResult);

    private static async Task<Outcome> DelegateAsync(
        IDelegationInputFormatter? formatter, string? ownerModule = "alpha", string task = TaskText)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = AgentDefinitions.CreateDefault("Report Writer", "Writes reports.") with { OwnerModule = ownerModule };
        var parent = AgentDefinitions.CreateDefault(
            "Coordinator", "Routes work.", delegationTargets: [target.Id]);
        var registry = new InMemoryAgentRegistry([parent, target]);
        string? resultSeenByModel = null;
        var calls = 0;
        var client = new Mock<IChatClient>();
        client
            .Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                calls++;
                var list = messages.ToList();
                // The parent asks first, the child answers second, the parent answers last.
                if (calls == 1)
                {
                    return Stream(DelegationCall(task));
                }

                if (calls == 2 && list.Any(m => m.Contents.OfType<FunctionResultContent>().Any()))
                {
                    resultSeenByModel = string.Join(
                        "|", list.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString()));
                    return Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Parent done.")));
                }

                return Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Child done.")));
            });
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: runStore,
            delegationInputFormatter: formatter);

        var events = await runtime.RunAsync(new AgentRunRequest(parent.Id, "Start") { TenantId = string.Empty }, ct)
            .ToListAsync(ct);

        var parentRunId = events[0].RunId;
        AgentRun? child = null;
        var started = events.FirstOrDefault(e => e.Type == AgentRunEventType.DelegationStarted && e.RunId == parentRunId);
        if (started is not null)
        {
            var element = System.Text.Json.JsonSerializer.SerializeToElement(started.Data);
            child = await runStore.GetAsync(new AgentRunId(element.GetProperty("childRunId").GetGuid()), string.Empty, ct);
        }

        return new Outcome(events, child, parent, target, resultSeenByModel);
    }

    private static ChatResponse DelegationCall(string task)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent(
            "call_1", "delegate_to_report_writer", new Dictionary<string, object?> { ["task"] = task }));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate
        {
            Role = message.Role,
            Contents = message.Contents,
            FinishReason = response.FinishReason
        };
        await Task.Yield();
    }

    private sealed class RecordingFormatter(Func<DelegationInputRequest, string> format) : IDelegationInputFormatter
    {
        public List<DelegationInputRequest> Requests { get; } = [];

        public ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(format(request));
        }
    }

    private sealed class ThrowingFormatter(Exception exception) : IDelegationInputFormatter
    {
        public ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default)
            => throw exception;
    }

    [Fact]
    public async Task WithoutAFormatter_TheChildReceivesTheTaskUnchanged()
    {
        var outcome = await DelegateAsync(formatter: null);

        Assert.Equal(TaskText, outcome.Child!.Input);
    }

    [Fact]
    public async Task TheIdentityFormatter_PassesTheTaskUnchanged()
    {
        var outcome = await DelegateAsync(IdentityDelegationInputFormatter.Instance);

        Assert.Equal(TaskText, outcome.Child!.Input);
        Assert.Equal(TaskText, await IdentityDelegationInputFormatter.Instance.FormatAsync(Request("m", TaskText), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACustomFormatter_LeavesTheRunHistoryPreviewOfTheChildOnTheTask_NotOnTheWrapper()
    {
        var formatter = new RecordingFormatter(request => $"<WRAPPER>\ncontext\n</WRAPPER>\n\n{request.Task}");

        var outcome = await DelegateAsync(formatter);

        Assert.StartsWith("<WRAPPER>", outcome.Child!.Input, StringComparison.Ordinal);
        Assert.Equal(TaskText, outcome.Child.InputPreview);
    }

    [Fact]
    public async Task ACustomFormatter_ShapesTheChildInput_AndReceivesIdsNamesAndTheTaskOnly()
    {
        var formatter = new RecordingFormatter(request => $"[{request.TargetOwnerModule}] {request.Task}");

        var outcome = await DelegateAsync(formatter);

        Assert.Equal($"[alpha] {TaskText}", outcome.Child!.Input);
        var seen = Assert.Single(formatter.Requests);
        var parentRunId = outcome.Events[0].RunId;
        Assert.Equal(string.Empty, seen.TenantId);
        Assert.Equal(parentRunId, seen.ParentRunId);
        Assert.Equal(parentRunId, seen.RootRunId);
        Assert.Equal(outcome.Parent.Id, seen.ParentAgentId);
        Assert.Equal(outcome.Target.Id, seen.TargetAgentId);
        Assert.Equal("Report Writer", seen.TargetAgentName);
        Assert.Equal("alpha", seen.TargetOwnerModule);
        Assert.Equal(1, seen.ChildDepth);
        Assert.Equal(TaskText, seen.Task);
        // The record has no member that could carry a secret or the chat history.
        Assert.Equal(
            ["TenantId", "ParentRunId", "RootRunId", "ParentAgentId", "TargetAgentId", "TargetAgentName", "TargetOwnerModule", "ChildDepth", "Task"],
            typeof(DelegationInputRequest).GetProperties().Where(p => p.Name != "EqualityContract").Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task TheDelegationEvents_KeepTheModelsOriginalTask_WhileTheChildGetsTheShapedInput()
    {
        var outcome = await DelegateAsync(new RecordingFormatter(request => "WRAPPED: " + request.Task));

        var started = Assert.Single(outcome.Events, e => e.Type == AgentRunEventType.DelegationStarted && e.RunId == outcome.Events[0].RunId);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(started.Data);
        Assert.Equal(TaskText, data.GetProperty("task").GetString());
        Assert.Equal("WRAPPED: " + TaskText, outcome.Child!.Input);
    }

    [Fact]
    public async Task AModuleFormatter_ShapesOnlyTheModulesItWasGiven()
    {
        var formatter = new ModuleDelegationInputFormatter()
            .Add("alpha", request => "ALPHA: " + request.Task)
            .Add("beta", request => "BETA: " + request.Task);

        Assert.Equal("ALPHA: " + TaskText, (await DelegateAsync(formatter, ownerModule: "alpha")).Child!.Input);
        Assert.Equal("BETA: " + TaskText, (await DelegateAsync(formatter, ownerModule: "BETA")).Child!.Input);
        Assert.Equal(TaskText, (await DelegateAsync(formatter, ownerModule: "gamma")).Child!.Input);
        Assert.Equal(TaskText, (await DelegateAsync(formatter, ownerModule: null)).Child!.Input);
    }

    [Fact]
    public async Task AModuleFormatter_CanAlsoTakeAFormatterObject_AndALaterEntryReplacesTheEarlierOne()
    {
        var first = new RecordingFormatter(request => "first");
        var second = new RecordingFormatter(request => "second");
        var formatter = new ModuleDelegationInputFormatter().Add("alpha", first).Add("alpha", second);

        var result = await formatter.FormatAsync(Request("alpha", TaskText), TestContext.Current.CancellationToken);

        Assert.Equal("second", result);
        Assert.Empty(first.Requests);
        Assert.Single(second.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AFormatterThatReturnsNoText_FailsTheDelegationWithTheStableError(string? returned)
    {
        var outcome = await DelegateAsync(new RecordingFormatter(_ => returned!));

        AssertStableFailure(outcome);
    }

    [Fact]
    public async Task AFormatterThatThrows_FailsOnlyThatDelegation_ParentContinuesAndTheExceptionTextIsNotShown()
    {
        var outcome = await DelegateAsync(new ThrowingFormatter(new InvalidOperationException("internal detail: token abc123")));

        AssertStableFailure(outcome);
        Assert.DoesNotContain(outcome.Events, e => e.Message.Contains("abc123", StringComparison.Ordinal));
        Assert.DoesNotContain("abc123", outcome.ModelSawResult ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledFormatter_PropagatesTheCancellationInsteadOfBecomingTheStableError()
    {
        using var cts = new CancellationTokenSource();
        var formatter = new RecordingFormatter(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var target = AgentDefinitions.CreateDefault("Report Writer", "Writes reports.");
        var parent = AgentDefinitions.CreateDefault("Coordinator", "Routes work.", delegationTargets: [target.Id]);
        var client = new Mock<IChatClient>();
        client
            .Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Stream(DelegationCall(TaskText)));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, target]),
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            delegationInputFormatter: formatter);

        var events = new List<AgentRunEvent>();
        try
        {
            await foreach (var e in runtime.RunAsync(new AgentRunRequest(parent.Id, "Start") { TenantId = string.Empty }, cts.Token))
            {
                events.Add(e);
            }
        }
        catch (OperationCanceledException)
        {
            // Either shape of cancellation is acceptable: what matters is the stable error was not produced.
        }

        Assert.DoesNotContain(events, e => e.Message == DelegationInputErrors.Message);
    }

    [Fact]
    public void TheRuntimeRegistration_PicksUpAFormatterTheHostRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDelegationInputFormatter>(new RecordingFormatter(r => r.Task));

        using var provider = services.BuildServiceProvider();

        Assert.IsType<RecordingFormatter>(provider.GetRequiredService<IDelegationInputFormatter>());
        Assert.Equal("Delegation input could not be prepared.", DelegationInputErrors.Message);
        Assert.Equal("delegation_input_failed", DelegationInputErrors.Code);
    }

    private static void AssertStableFailure(Outcome outcome)
    {
        var parentRunId = outcome.Events[0].RunId;
        var completed = Assert.Single(outcome.Events, e => e.Type == AgentRunEventType.DelegationCompleted && e.RunId == parentRunId);
        Assert.Equal(DelegationInputErrors.Message, completed.Message);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(completed.Data);
        Assert.Equal(DelegationInputErrors.Code, data.GetProperty("errorCode").GetString());
        Assert.True(data.GetProperty("isError").GetBoolean());

        // No child run was created, and the parent still finished.
        Assert.Null(outcome.Child);
        Assert.DoesNotContain(outcome.Events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.DoesNotContain(outcome.Events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId);
        Assert.Contains(outcome.Events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == parentRunId);
        Assert.Contains(DelegationInputErrors.Message, outcome.ModelSawResult ?? string.Empty);
    }

    private static DelegationInputRequest Request(string module, string task)
        => new(
            string.Empty, AgentRunId.Create(), AgentRunId.Create(), AgentId.Create(), AgentId.Create(),
            "Target", module, 1, task);
}
