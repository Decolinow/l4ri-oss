using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Tests.Shared;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary><c>ask_user_question</c> pauses the run until the user answers, skips the question or lets it expire.</summary>
public sealed class UserQuestionTests
{
    private const string Ask = UserQuestionTool.Name;
    private const string Tenant = "tenant-1";
    private const string User = "user-1";

    private const string Arguments = """
        {"questions":[{"header":"Format","question":"Which format do you want?","options":[
          {"label":"Table (Recommended)","description":"Compact"},{"label":"List"}]}]}
        """;

    private static readonly UserQuestionAnswer[] Table = [new(["Table (Recommended)"], null)];

    public static TheoryData<string> BrokenArguments => new()
    {
        """{}""",
        """{"questions":[]}""",
        """{"questions":"which?"}""",
        Questions(Enumerable.Repeat(Question(), 5)),
        Questions([Question(header: " ")]),
        Questions([Question(question: new string('q', 501))]),
        Questions([Question(labels: ["Only one"])]),
        Questions([Question(labels: ["a", "b", "c", "d", "e"])]),
        Questions([Question(labels: ["Same", "same"])]),
        Questions([Question(labels: ["Table", "Other..."])]),
        Questions([Question(labels: [new string('l', 61), "b"])]),
        """{"questions":[{"header":"H","question":"Q?","options":[{"label":"a","description":5},{"label":"b"}]}]}""",
        """{"questions":[{"header":"H","question":"Q?","options":[{"label":"a","preview":5},{"label":"b"}]}]}""",
        Questions([new { header = "H", question = "Q?", options = new object[] { new { label = "a", preview = new string('p', 1001) }, new { label = "b" } } }]),
        """{"questions":[{"header":"H","question":"Q?","multiSelect":"yes","options":[{"label":"a"},{"label":"b"}]}]}"""
    };

    [Theory]
    [MemberData(nameof(BrokenArguments))]
    public async Task ACallThatBreaksARule_GetsInvalidArguments_AndDoesNotPause(string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", arguments), Text("done")]);

        var events = await fixture.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.UserQuestionAsked);
        var result = Data(events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.Equal(ToolErrorCodes.InvalidArguments, result.GetProperty("errorCode").GetString());
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(events[0].RunId, Tenant, ct))!.State);
    }

    [Fact]
    public async Task AQuestionAGuardRefuses_IsNotAsked_AndTheModelReadsWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")], guards: [new RefusingGuard()]);

        var events = await fixture.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.UserQuestionAsked);
        var result = Data(events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.Equal(ToolErrorCodes.Denied, result.GetProperty("errorCode").GetString());
        Assert.Equal("Not asked: Only the screen does this.", result.GetProperty("result").GetString());
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(events[0].RunId, Tenant, ct))!.State);
    }

    private sealed class RefusingGuard : Lari.AI.Core.Runs.Ports.IUserQuestionGuard
    {
        public string? Refuse(IReadOnlyList<UserQuestion> questions) => "Only the screen does this.";
    }

    [Theory]
    [InlineData("A header that is far too long", "A header that is")]
    [InlineData("Fifteen chars a and more", "Fifteen chars a")]
    [InlineData("123456789012345\U0001F600", "123456789012345")]
    public async Task AHeaderThatIsTooLong_IsCut_AndTheQuestionIsAsked(string header, string shown)
    {
        var fixture = Fixture.Create([Call("call-1", Questions([Question(header: header)]))]);

        var events = await fixture.RunAsync();

        var asked = Data(events.Single(e => e.Type == AgentRunEventType.UserQuestionAsked));
        Assert.Equal(shown, asked.GetProperty("questions")[0].GetProperty("header").GetString());
    }

    [Fact]
    public async Task TheCall_PausesTheRun_AndPublishesTheQuestion()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var before = DateTimeOffset.UtcNow;

        var events = await fixture.RunAsync();

        var asked = Data(events.Single(e => e.Type == AgentRunEventType.UserQuestionAsked));
        Assert.Equal("call-1", asked.GetProperty("toolCallId").GetString());
        var question = asked.GetProperty("questions")[0];
        Assert.Equal("Format", question.GetProperty("header").GetString());
        Assert.False(question.GetProperty("multiSelect").GetBoolean());
        Assert.Equal("Compact", question.GetProperty("options")[0].GetProperty("description").GetString());
        Assert.InRange(asked.GetProperty("expiresAt").GetDateTimeOffset(), before.AddMinutes(1439), before.AddMinutes(1441));

        var run = (await fixture.RunStore.GetAsync(events[0].RunId, Tenant, ct))!;
        Assert.Equal(AgentRunState.WaitingForInput, run.State);
        Assert.Equal("call-1", run.ToolCallCheckpoint!.UserQuestion!.CallId);
        Assert.Null(run.ToolCallCheckpoint.WaitingForApprovalCallId);
        Assert.Equal(1, run.ToolCallCheckpoint.RootBudget!.UserQuestions);
        Assert.True(run.AllowsUserQuestions);

        var tool = Assert.Single(fixture.ToolsOffered[0], t => t.Name == Ask);
        var schema = ((AIFunctionDeclaration)tool).JsonSchema.GetProperty("properties").GetProperty("questions");
        Assert.Equal("array", schema.GetProperty("type").GetString());
        Assert.Equal(4, schema.GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public async Task AnOptionPreview_IsPublished_AndKeptWithTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Questions([new
        {
            header = "Layout",
            question = "Which?",
            options = new object[] { new { label = "a", preview = "\n  | A |\r\n" }, new { label = "b" } }
        }]))]);

        var events = await fixture.RunAsync();

        var options = Data(events.Single(e => e.Type == AgentRunEventType.UserQuestionAsked)).GetProperty("questions")[0].GetProperty("options");
        Assert.Equal("  | A |", options[0].GetProperty("preview").GetString());
        Assert.Equal(JsonValueKind.Null, options[1].GetProperty("preview").ValueKind);
        var run = (await fixture.RunStore.GetAsync(events[0].RunId, Tenant, ct))!;
        Assert.Equal("  | A |", run.ToolCallCheckpoint!.UserQuestion!.Questions[0].Options[0].Preview);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TheTool_IsNotOffered_WhenTheRunCannotBeAnswered(bool allows, bool enabled)
    {
        var fixture = Fixture.Create([Text("done")], new UserQuestionOptions { Enabled = enabled });

        await fixture.RunAsync(allows: allows);

        Assert.DoesNotContain(fixture.ToolsOffered[0], t => t.Name == Ask);
    }

    // ask_user_question is offered only to a run that can be answered, so the tool list differs between turns of one conversation.
    // A provider that signs reasoning against the request prefix (Anthropic) refuses a block signed with the other list.
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task SignedReasoningOfAnEarlierTurn_IsReplayed_OnlyWithTheToolsItWasSignedWith(bool first, bool second, bool replayed)
    {
        var fixture = Fixture.Create(
            [[new TextReasoningContent("thought") { ProtectedData = "signed" }, new TextContent("one")], Text("two")]);

        await fixture.RunAsync(allows: first);
        await fixture.RunAsync(allows: second, sameSession: true, input: "again");

        var reasoning = Assert.Single(fixture.Request(1).SelectMany(message => message.Contents).OfType<TextReasoningContent>());
        Assert.Equal("thought", reasoning.Text);
        Assert.Equal(replayed ? "signed" : null, reasoning.ProtectedData);
    }

    [Fact]
    public async Task ACallToTheToolThatWasNotOffered_DoesNotPause()
    {
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")]);

        var events = await fixture.RunAsync(allows: false);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.UserQuestionAsked);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnAnswer_IsTheResultOfTheCall_OnTheSameAndOnARestartedRuntime(bool withSession, bool restarted)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")]);
        var runId = (await fixture.RunAsync(withSession: withSession))[0].RunId;
        var runtime = restarted ? fixture.CreateRuntime() : fixture.Runtime;

        await runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        var events = await runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        var completed = Data(events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.False(completed.GetProperty("isError").GetBoolean());
        Assert.Equal(
            """{"status":"answered","answers":[{"header":"Format","selected":["Table (Recommended)"],"other":null}]}""",
            completed.GetProperty("result").GetString());
        Assert.Equal(completed.GetProperty("result").GetString(), fixture.ResultSeenByTheModel("call-1"));
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);

        var answered = Data(await fixture.StreamAsync(runId).ContinueWith(t => t.Result.Single(e => e.Type == AgentRunEventType.UserQuestionAnswered), ct));
        Assert.Equal("answered", answered.GetProperty("status").GetString());
        Assert.Equal("call-1", answered.GetProperty("toolCallId").GetString());
        Assert.False(answered.TryGetProperty("answers", out _));
    }

    [Fact]
    public async Task Resume_WithoutAnAnswer_RepeatsTheQuestion_AndKeepsTheRunWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;

        var events = await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.Equal(AgentRunEventType.UserQuestionAsked, Assert.Single(events).Type);
        Assert.Equal(AgentRunState.WaitingForInput, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
    }

    [Fact]
    public async Task TheFirstAnswerWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")]);
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", [new([], "something else")], ct));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.DismissUserQuestionAsync(runId, Tenant, "call-1", ct));
        Assert.Equal(
            "Table (Recommended)",
            (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.ToolCallCheckpoint!.UserQuestion!.Response!.Answers[0].Selected[0]);
    }

    [Theory]
    [InlineData("another-tenant", "call-1")]
    [InlineData(Tenant, "call-2")]
    public async Task AnAnswer_ForAnotherTenantOrCall_IsRefused(string tenantId, string toolCallId)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, tenantId, toolCallId, Table, ct));
    }

    public static TheoryData<UserQuestionAnswer[]> BrokenAnswers => new()
    {
        Array.Empty<UserQuestionAnswer>(),
        new UserQuestionAnswer[] { new([], null) },
        new UserQuestionAnswer[] { new([], "  ") },
        new UserQuestionAnswer[] { new(["Graph"], null) },
        new UserQuestionAnswer[] { new(["List", "Table (Recommended)"], null) },
        new UserQuestionAnswer[] { new(["List"], "and more") },
        new UserQuestionAnswer[] { new([], new string('x', 2001)) },
        new UserQuestionAnswer[] { new(["List"], null), new(["List"], null) }
    };

    [Theory]
    [MemberData(nameof(BrokenAnswers))]
    public async Task AnInvalidAnswer_IsRefused_AndNothingIsRecorded(UserQuestionAnswer[] answers)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;

        var refused = await Assert.ThrowsAsync<UserQuestionAnswerException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", answers, ct));

        Assert.NotEmpty(refused.Errors);
        Assert.Null((await fixture.RunStore.GetAsync(runId, Tenant, ct))!.ToolCallCheckpoint!.UserQuestion!.Response);
    }

    [Fact]
    public async Task ADismissedQuestion_TellsTheModelToGoOnWithoutAnswers()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")]);
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.DismissUserQuestionAsync(runId, Tenant, "call-1", ct);
        await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        var result = JsonDocument.Parse(fixture.ResultSeenByTheModel("call-1")!).RootElement;
        Assert.Equal("dismissed", result.GetProperty("status").GetString());
        Assert.False(result.TryGetProperty("answers", out _));
        Assert.Contains("sensible default", result.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredQuestion_CannotBeAnswered_AndResumingGoesOnWithoutAnswers()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")], new UserQuestionOptions { TimeoutMinutes = 0 });
        var runId = (await fixture.RunAsync())[0].RunId;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct));
        await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.Equal("expired", JsonDocument.Parse(fixture.ResultSeenByTheModel("call-1")!).RootElement.GetProperty("status").GetString());
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
    }

    [Fact]
    public async Task TheLimitOfQuestionsPerRequest_IsAnErrorResult_AfterItIsReached()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create(
            [Call("call-1", Arguments), Call("call-2", Arguments), Text("done")],
            new UserQuestionOptions { MaxPerRun = 1 });
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        var events = await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.UserQuestionAsked);
        var refused = Data(events.Last(e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.Equal(ToolErrorCodes.Limited, refused.GetProperty("errorCode").GetString());
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
    }

    [Fact]
    public async Task OnceTheQuestionsAreSpent_TheAnswerAndTheDelegatedTask_SayNotToAskAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.CreateAskingThenDelegating(new UserQuestionOptions { MaxPerRun = 1 });
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.Contains("Do not ask for anything else", fixture.ResultSeenByTheModel("call-1"), StringComparison.Ordinal);
        var task = Assert.Single(fixture.ChildInputs);
        Assert.StartsWith("Write it.", task, StringComparison.Ordinal);
        Assert.Contains("Do not ask for anything else", task, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQuestionAndAnApprovalInOneRound_PauseOneAfterTheOther_AndNeitherSatisfiesTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Calls(new("call-1", Ask, ParseArguments(Arguments)), new("call-2", "Publish")), Text("done")]);
        var runId = (await fixture.RunAsync())[0].RunId;

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => fixture.Runtime.ApproveToolAsync(runId, Tenant, "call-1", "approver-1", cancellationToken: ct));
        Assert.False(await fixture.RunStore.TryDecideToolCallAsync(runId, Tenant, "call-1", approved: true, cancellationToken: ct));
        Assert.False(await fixture.RunStore.TryDecideToolCallAsync(runId, Tenant, "call-2", approved: true, cancellationToken: ct));

        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        var events = await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Empty(fixture.Invoked);
        var run = (await fixture.RunStore.GetAsync(runId, Tenant, ct))!;
        Assert.Equal(AgentRunState.WaitingForApproval, run.State);
        Assert.Null(run.ToolCallCheckpoint!.UserQuestion);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-2", Table, ct));

        await fixture.Runtime.ApproveToolAsync(runId, Tenant, "call-2", "approver-1", cancellationToken: ct);
        await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);

        Assert.Equal("Publish", Assert.Single(fixture.Invoked));
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
    }

    [Fact]
    public async Task CancellingAWaitingRun_EndsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.CancelWaitingRunAsync(runId, Tenant, ct);

        Assert.Equal(AgentRunState.Cancelled, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct));
    }

    [Fact]
    public async Task ASupersededQuestion_IsDismissedAndItsRunEnds_WithoutAnotherModelCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;

        Assert.True(await fixture.Runtime.SupersedeUserQuestionAsync(runId, Tenant, ct));
        Assert.False(await fixture.Runtime.SupersedeUserQuestionAsync(runId, Tenant, ct));

        Assert.Single(fixture.ToolsOffered);
        Assert.Equal(AgentRunState.Cancelled, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
        var events = await fixture.StreamAsync(runId);
        Assert.Equal("dismissed", Data(events.Single(e => e.Type == AgentRunEventType.UserQuestionAnswered)).GetProperty("status").GetString());
        Assert.Equal("question_superseded", Data(events.Single(e => e.Type == AgentRunEventType.RunCancelled)).GetProperty("reason").GetString());
        // The session keeps the call with its result, so the next turn's history is complete.
        var history = await fixture.ChatStore.GetHistoryAsync(fixture.SessionId, Tenant, cancellationToken: ct);
        Assert.Contains(history, message => JsonSerializer.Serialize(message).Contains("dismissed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADelegatedSpecialist_Asks_TheRootWaits_AndTheAnswerCompletesBoth()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.CreateDelegation();

        var events = await fixture.RunAsync(withSession: false);
        var rootId = events[0].RunId;
        var childId = events.First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != rootId).RunId;

        var root = (await fixture.RunStore.GetAsync(rootId, Tenant, ct))!;
        Assert.Equal(AgentRunState.WaitingForInput, root.State);
        Assert.Equal(1, root.ToolCallCheckpoint!.RootBudget!.UserQuestions);
        Assert.Contains(events, e => e.Type == AgentRunEventType.UserQuestionAsked && e.RunId == childId);
        // The routes accept the child run id: its owner is the root run's.
        Assert.Equal(User, (await fixture.RunStore.GetAsync(childId, Tenant, ct))!.UserId);
        var target = await DelegatedApproval.ResolveAsync(fixture.RunStore, rootId, Tenant, "call-1", ct);
        Assert.Equal(childId, target);

        var runtime = fixture.CreateRuntime();
        await runtime.AnswerUserQuestionAsync(target, Tenant, "call-1", Table, ct);
        await runtime.ResumeAsync(target, Tenant, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(childId, Tenant, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(rootId, Tenant, ct))!.State);
        var rootStream = await fixture.StreamAsync(rootId);
        Assert.Contains(rootStream, e => e.Type == AgentRunEventType.UserQuestionAsked && e.SourceRunId == childId);
        Assert.Contains(rootStream, e => e.Type == AgentRunEventType.UserQuestionAnswered && e.SourceRunId == childId);
        // The parent is told that the user was asked and what was answered, not only what the child said.
        var delegation = fixture.ResultSeenByTheModel("call-delegate")!;
        Assert.StartsWith("child done", delegation, StringComparison.Ordinal);
        Assert.Contains("the user answered", delegation, StringComparison.Ordinal);
        Assert.Contains("Table (Recommended)", delegation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelegatedQuestion_WhenSupersededOrCancelledOnTheRoot_EndsTheWholeChain(bool supersede)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.CreateDelegation();
        var events = await fixture.RunAsync(withSession: false);
        var rootId = events[0].RunId;
        var childId = events.First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != rootId).RunId;

        if (supersede)
        {
            Assert.True(await fixture.Runtime.SupersedeUserQuestionAsync(rootId, Tenant, ct));
        }
        else
        {
            await fixture.Runtime.CancelWaitingRunAsync(rootId, Tenant, ct);
        }

        Assert.Equal(AgentRunState.Cancelled, (await fixture.RunStore.GetAsync(rootId, Tenant, ct))!.State);
        Assert.Equal(AgentRunState.Cancelled, (await fixture.RunStore.GetAsync(childId, Tenant, ct))!.State);
    }

    /// <summary>The chat dismisses the question and starts the next run while the dismissed one has still to resume.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewRunInTheSession_WhileTheDismissedOneResumes_LeavesBothWithAValidHistory(bool resumeFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("first after"), Text("second after"), Text("third")]);
        var runId = (await fixture.RunAsync())[0].RunId;
        await fixture.Runtime.DismissUserQuestionAsync(runId, Tenant, "call-1", ct);

        if (resumeFirst)
        {
            await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);
            await fixture.RunAsync(input: "never mind", sameSession: true);
        }
        else
        {
            await fixture.RunAsync(input: "never mind", sameSession: true);
            await fixture.Runtime.ResumeAsync(runId, Tenant, ct).ToListAsync(ct);
        }

        var resumed = fixture.Request(resumeFirst ? 1 : 2);
        AssertToolCallsArePaired(resumed);
        AssertToolCallsArePaired(fixture.Request(resumeFirst ? 2 : 1));
        // The resumed run goes on from where it paused; the later message belongs to the other run.
        if (!resumeFirst)
        {
            Assert.DoesNotContain(resumed, message => message.Text == "never mind");
        }

        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);

        await fixture.RunAsync(input: "and now?", sameSession: true);
        var later = fixture.Request(3);
        AssertToolCallsArePaired(later);
        Assert.Contains("dismissed", fixture.ResultSeenByTheModel("call-1"), StringComparison.Ordinal);
    }

    private static void AssertToolCallsArePaired(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = 0; index < messages.Count; index++)
        {
            var calls = messages[index].Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToList();
            if (calls.Count > 0)
            {
                Assert.True(index + 1 < messages.Count, "A tool call has no result.");
                Assert.Equal(calls, messages[index + 1].Contents.OfType<FunctionResultContent>().Select(result => result.CallId));
            }

            if (messages[index].Role == ChatRole.Tool)
            {
                Assert.True(index > 0 && messages[index - 1].Contents.OfType<FunctionCallContent>().Any(), "A tool result is away from its call.");
            }
        }
    }

    [Fact]
    public async Task TheSweep_ExpiresAnOverdueQuestion_AndTheOrchestratorResumesItsRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments), Text("done")], new UserQuestionOptions { TimeoutMinutes = 0 });
        var runId = (await fixture.RunAsync())[0].RunId;
        var dispatcher = new RecordingDispatcher();

        var handedOver = await Sweeper(fixture, dispatcher).SweepAsync(ct);

        Assert.Equal(1, handedOver);
        Assert.Equal(runId, Assert.Single(dispatcher.Runs));
        var orchestrator = new SingleNodeAgentRunOrchestrator(fixture.Runtime, fixture.RunStore);
        await orchestrator.ProcessRunAsync(runId, Tenant, ct).ToListAsync(ct);
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, Tenant, ct))!.State);
        Assert.Contains("\"expired\"", fixture.ResultSeenByTheModel("call-1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSweep_LeavesAQuestionInTime_AndRestartsARecordedResponseOnlyWhenItStaysUnresumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;
        var dispatcher = new RecordingDispatcher();
        var sweeper = Sweeper(fixture, dispatcher);
        await Task.Delay(20, ct);

        Assert.Equal(0, await sweeper.SweepAsync(ct));
        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        Assert.Equal(0, await sweeper.SweepAsync(ct));
        Assert.Equal(1, await sweeper.SweepAsync(ct));

        Assert.Equal(runId, Assert.Single(dispatcher.Runs));
    }

    [Fact]
    public async Task TheSweep_DoesNotContinueARunOfASuspendedTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = Fixture.Create([Call("call-1", Arguments)]);
        var runId = (await fixture.RunAsync())[0].RunId;
        var tenants = new Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        var tenant = await tenants.CreateAsync(
            new Lari.AI.Core.Identity.Domain.Tenant(Tenant, Tenant, Lari.AI.Core.Identity.Domain.TenantStatus.Active, false, now, now), ct);
        await tenants.UpdateAsync(tenant with { Status = Lari.AI.Core.Identity.Domain.TenantStatus.Suspended }, ct);
        await fixture.Runtime.AnswerUserQuestionAsync(runId, Tenant, "call-1", Table, ct);
        var dispatcher = new RecordingDispatcher();
        var sweeper = Sweeper(fixture, dispatcher, tenants);

        Assert.Equal(0, await sweeper.SweepAsync(ct));
        Assert.Equal(0, await sweeper.SweepAsync(ct));
        Assert.Empty(dispatcher.Runs);
    }

    private static UserQuestionExpiryService Sweeper(
        Fixture fixture, IRunContinuationDispatcher dispatcher, Lari.AI.Core.Identity.Ports.ITenantStore? tenants = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton<IAgentRuntime>(fixture.Runtime)
            .AddSingleton(dispatcher);
        if (tenants is not null)
        {
            collection.AddSingleton(tenants);
        }

        var services = collection.BuildServiceProvider();
        return new UserQuestionExpiryService(fixture.RunStore, services, NullLogger<UserQuestionExpiryService>.Instance);
    }

    private sealed class RecordingDispatcher : IRunContinuationDispatcher
    {
        public List<AgentRunId> Runs { get; } = [];

        public ValueTask DispatchAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
        {
            Runs.Add(runId);
            return ValueTask.CompletedTask;
        }
    }

    private static object Question(string header = "Format", string question = "Which?", string[]? labels = null)
        => new { header, question, options = (labels ?? ["a", "b"]).Select(label => new { label }).ToArray() };

    private static string Questions(IEnumerable<object> questions) => JsonSerializer.Serialize(new { questions = questions.ToArray() });

    private static JsonElement Data(AgentRunEvent runEvent) => JsonSerializer.SerializeToElement(runEvent.Data);

    private static Dictionary<string, object?> ParseArguments(string json)
        => JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!;

    private static AIContent[] Call(string callId, string arguments) => [new FunctionCallContent(callId, Ask, ParseArguments(arguments))];

    private static AIContent[] Calls(params FunctionCallContent[] calls) => [.. calls];

    private static AIContent[] Text(string text) => [new TextContent(text)];

    private sealed class Fixture
    {
        private readonly List<List<ChatMessage>> _requests = [];

        public required InMemoryRunStore RunStore { get; init; }
        public required InMemoryChatStore ChatStore { get; init; }
        public InMemoryRunEventBus EventBus { get; } = new();
        public List<List<AITool>> ToolsOffered { get; } = [];
        public List<string> Invoked { get; } = [];
        public List<string> ChildInputs { get; } = [];
        public InMemoryAgentRuntime Runtime { get; private set; } = null!;
        public Func<InMemoryAgentRuntime> CreateRuntime { get; private set; } = null!;
        public AgentId AgentId { get; private set; } = null!;
        public Guid SessionId { get; private set; }

        /// <summary>One agent with <c>ask_user_question</c> and a tool that needs approval; the model plays the given turns.</summary>
        public static Fixture Create(
            AIContent[][] turns,
            UserQuestionOptions? options = null,
            Lari.AI.Core.Runs.Ports.IUserQuestionGuard[]? guards = null)
        {
            var agent = AgentDefinitions.CreateDefault("Asker", "Desc", "System Prompt") with
            {
                Tools = new List<ToolDescriptor>
                {
                    UserQuestionTool.Descriptor,
                    new("Publish", "Publishes", []) { RequiresApproval = true }
                }
            };
            var queue = new Queue<AIContent[]>(turns);
            return Build([agent], agent.Id, (_, _) => queue.Dequeue(), options, guards);
        }

        /// <summary>A root agent that asks the user and then delegates to a writer.</summary>
        public static Fixture CreateAskingThenDelegating(UserQuestionOptions options)
        {
            var child = AgentDefinitions.CreateDefault("Writer", "Writes.", "You write.");
            var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", "You orchestrate.", delegationTargets: [child.Id]) with
            {
                Tools = new List<ToolDescriptor> { UserQuestionTool.Descriptor }
            };
            Fixture? fixture = null;
            fixture = Build([parent, child], parent.Id, (history, offered) =>
            {
                if (!offered.Contains("delegate_to_writer"))
                {
                    fixture!.ChildInputs.Add(history.Last(message => message.Role == ChatRole.User).Text);
                    return Text("written");
                }

                if (Result(history, "call-1") is null)
                {
                    return Call("call-1", Arguments);
                }

                return Result(history, "call-delegate") is null
                    ? [new FunctionCallContent("call-delegate", "delegate_to_writer", new Dictionary<string, object?> { ["task"] = "Write it." })]
                    : Text("root done");
            }, options);
            return fixture;
        }

        /// <summary>A root agent that delegates to a specialist, which asks the user.</summary>
        public static Fixture CreateDelegation()
        {
            var child = AgentDefinitions.CreateDefault("Specialist", "Asks.", "You are a specialist.") with
            {
                Tools = new List<ToolDescriptor> { UserQuestionTool.Descriptor }
            };
            var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", "You orchestrate.", delegationTargets: [child.Id]);
            return Build([parent, child], parent.Id, (history, offered) =>
            {
                if (offered.Contains("delegate_to_specialist"))
                {
                    return Result(history, "call-delegate") is null
                        ? [new FunctionCallContent("call-delegate", "delegate_to_specialist", new Dictionary<string, object?> { ["input"] = "Ask." })]
                        : Text("root done");
                }

                return Result(history, "call-1") is null ? Call("call-1", Arguments) : Text("child done");
            });
        }

        private static Fixture Build(
            AgentDefinition[] agents,
            AgentId agentId,
            Func<List<ChatMessage>, HashSet<string>, AIContent[]> model,
            UserQuestionOptions? options = null,
            Lari.AI.Core.Runs.Ports.IUserQuestionGuard[]? guards = null)
        {
            var fixture = new Fixture { RunStore = new InMemoryRunStore(), ChatStore = new InMemoryChatStore() };
            var client = new Mock<IChatClient>();
            client.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<ChatMessage> messages, ChatOptions? chat, CancellationToken _) =>
                {
                    var history = messages.ToList();
                    fixture._requests.Add(history);
                    fixture.ToolsOffered.Add(chat?.Tools?.ToList() ?? []);
                    return Stream(model(history, chat?.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? []));
                });

            var invoker = new Mock<IToolInvoker>();
            invoker.Setup(i => i.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
                .Returns((ToolInvocationContext context, CancellationToken _) =>
                {
                    fixture.Invoked.Add(context.ToolName);
                    return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
                });

            var access = new AccessFixture();
            access.SeedAsync(Tenant, User, permissions: [LariPermissions.ToolsExecute]).GetAwaiter().GetResult();
            var registry = new InMemoryAgentRegistry(agents);
            var tools = new InMemoryToolRegistry();
            tools.RegisterAsync(new UserQuestionTools()).AsTask().GetAwaiter().GetResult();
            fixture.CreateRuntime = () => new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                toolInvoker: invoker.Object,
                toolRegistry: tools,
                runStore: fixture.RunStore,
                runEventBus: fixture.EventBus,
                sessionStore: fixture.ChatStore,
                messageStore: fixture.ChatStore,
                authorizationService: new DefaultAuthorizationService(access.Resolver),
                userQuestionOptions: options,
                userQuestionGuards: guards);
            fixture.Runtime = fixture.CreateRuntime();
            fixture.AgentId = agentId;
            return fixture;
        }

        public async Task<List<AgentRunEvent>> RunAsync(bool allows = true, bool withSession = true, string input = "go", bool sameSession = false)
        {
            SessionId = sameSession ? SessionId : Guid.NewGuid();
            return await Runtime.RunAsync(
                    new AgentRunRequest(AgentId, input)
                    {
                        TenantId = Tenant,
                        UserId = User,
                        SessionId = withSession ? SessionId.ToString() : null,
                        AllowsUserQuestions = allows
                    },
                    cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);
        }

        /// <summary>The run's stream as far as it was published; it stops when nothing more arrives.</summary>
        public async Task<List<AgentRunEvent>> StreamAsync(AgentRunId runId)
        {
            var events = new List<AgentRunEvent>();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            idle.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                await foreach (var runEvent in EventBus.SubscribeAsync(runId, cancellationToken: idle.Token))
                {
                    events.Add(runEvent);
                }
            }
            catch (OperationCanceledException)
            {
                // A paused run's stream stays open.
            }

            return events;
        }

        public IReadOnlyList<ChatMessage> Request(int index) => _requests[index];

        public string? ResultSeenByTheModel(string callId) => Result(_requests[^1], callId);

        private static string? Result(IEnumerable<ChatMessage> messages, string callId)
            => messages.SelectMany(message => message.Contents)
                .OfType<FunctionResultContent>()
                .LastOrDefault(result => result.CallId == callId)
                ?.Result?.ToString();

        private static async IAsyncEnumerable<ChatResponseUpdate> Stream(AIContent[] contents)
        {
            yield return new ChatResponseUpdate { Contents = [.. contents] };
            await Task.Yield();
        }
    }
}
