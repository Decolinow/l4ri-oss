using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static EvalFeedback Rating(string tenant, string user, string message, EvalRating rating, string id = "f1")
        => new(id, tenant, user, "s", message, null, rating, [], null, "Agent", [], null, Now, null);

    [Fact]
    public async Task ARatingOfTheSameMessageByTheSameUser_ReplacesTheEarlierOneAndKeepsItsId()
    {
        var store = new InMemoryEvalStore();
        var first = await store.UpsertFeedbackAsync(Rating("t", "u", "m1", EvalRating.Down, "f1"), TestContext.Current.CancellationToken);
        var second = await store.UpsertFeedbackAsync(Rating("t", "u", "m1", EvalRating.Up, "f2"), TestContext.Current.CancellationToken);
        await store.UpsertFeedbackAsync(Rating("t", "other", "m1", EvalRating.Down, "f3"), TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(EvalRating.Up, second.Rating);
        Assert.Equal(2, (await store.ListFeedbackAsync("t", Now.AddDays(-1), 10, TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task TheStore_NeverShowsOneTenantsDataToAnother()
    {
        var store = new InMemoryEvalStore();
        var saved = await store.UpsertFeedbackAsync(Rating("t", "u", "m1", EvalRating.Down), TestContext.Current.CancellationToken);
        await store.SaveCandidateAsync(new EvalCandidate("c1", "t", saved.Id, "hi", EvalCandidateKinds.Delegation, null, true, Now), TestContext.Current.CancellationToken);
        await store.SaveRunAsync(new EvalRunRecord("r1", "t", "u", "Completed", 1, [], Now, Now, null, "v1", null), TestContext.Current.CancellationToken);

        Assert.Null(await store.GetFeedbackAsync("other", saved.Id, TestContext.Current.CancellationToken));
        Assert.Empty(await store.ListCandidatesAsync("other", TestContext.Current.CancellationToken));
        Assert.Null(await store.GetRunAsync("other", "r1", TestContext.Current.CancellationToken));
        Assert.False(await store.DeleteCandidateAsync("other", "c1", TestContext.Current.CancellationToken));
        Assert.True(await store.DeleteCandidateAsync("t", "c1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LinkingACandidate_MarksTheRatingAndStartupInterruptsRunsThatWereRunning()
    {
        var store = new InMemoryEvalStore();
        var saved = await store.UpsertFeedbackAsync(Rating("t", "u", "m1", EvalRating.Down), TestContext.Current.CancellationToken);
        await store.LinkCandidateAsync("t", saved.Id, "c1", TestContext.Current.CancellationToken);
        await store.SaveRunAsync(new EvalRunRecord("r1", "t", "u", nameof(EvalJobState.Running), 1, [], Now, null, null, null, null), TestContext.Current.CancellationToken);

        var changed = await store.InterruptRunningAsync(Now.AddMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal("c1", (await store.GetFeedbackAsync("t", saved.Id, TestContext.Current.CancellationToken))!.CandidateId);
        Assert.Equal(1, changed);
        Assert.Equal(EvalRunStates.Interrupted, (await store.GetRunAsync("t", "r1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task AJob_IsSavedWhenItStartsAndWhenItEndsAndSurvivesInTheStore()
    {
        var store = new InMemoryEvalStore();
        var service = new EvalJobService(TimeProvider.System, store);
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "ok" })]);
        var simple = new EvalCase("S-1", "answers", [new EvalStep("hi")], ctx =>
        {
            ctx.Checks.Check("completed", ctx.Turns[0].State == "RunCompleted");
            return Task.CompletedTask;
        });

        var job = service.Start("t", "user-1", [simple], driver, new NoEvalJudge(),
            new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) })!;
        EvalRunRecord? record = null;
        for (var i = 0; i < 500 && record?.State != nameof(EvalJobState.Completed); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            record = await store.GetRunAsync("t", job.Id, TestContext.Current.CancellationToken);
        }

        Assert.Equal(nameof(EvalJobState.Completed), record!.State);
        Assert.Equal("user-1", record.StartedBy);
        Assert.True(record.Report!.Clean);
        Assert.Single(await service.ListAsync("t", 10, TestContext.Current.CancellationToken));
        Assert.Empty(await service.ListAsync("other", 10, TestContext.Current.CancellationToken));
    }
}
