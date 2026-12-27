using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Voice.Domain;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every <see cref="IRunStore"/> adapter must satisfy for the fields of a run record,
/// independent of backing storage. Subclass and implement <see cref="CreateStoreAsync"/>. Return <c>null</c>
/// when the adapter's backing infrastructure isn't reachable, so the tests skip rather than fail.
/// </summary>
public abstract class RunStoreContractTests : IAsyncLifetime
{
    private IRunStore? _store;

    protected abstract Task<IRunStore?> CreateStoreAsync();

    /// <summary>Override to release adapter-specific resources (connections, temp databases) after each test.</summary>
    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task CreateAsync_ThenGetAsync_RoundTripsTheDelegationLink()
    {
        var store = RequireStore();
        var parentAgent = new AgentId(Guid.NewGuid());
        var childAgent = new AgentId(Guid.NewGuid());
        var parentRunId = AgentRunId.Create();
        var rootRunId = AgentRunId.Create();
        var run = NewRun() with
        {
            ParentRunId = parentRunId,
            RootRunId = rootRunId,
            DelegationDepth = 2,
            DelegationChain = [parentAgent, childAgent],
            ParentChatClientName = "parent-client",
            ParentModelId = "parent-model"
        };

        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(parentRunId, loaded!.ParentRunId);
        Assert.Equal(rootRunId, loaded.RootRunId);
        Assert.Equal(2, loaded.DelegationDepth);
        Assert.Equal([parentAgent, childAgent], loaded.DelegationChain);
        Assert.Equal("parent-client", loaded.ParentChatClientName);
        Assert.Equal("parent-model", loaded.ParentModelId);
    }

    [Fact]
    public async Task CreateAsync_ThenGetAsync_KeepsTheInputOrigin()
    {
        var store = RequireStore();
        var run = NewRun() with { InputOrigin = InputOrigin.ChannelVoiceNote };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        var stored = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(InputOrigin.ChannelVoiceNote, stored?.InputOrigin);
    }

    [Fact]
    public async Task SetToolCallCheckpointAsync_RoundTripsEveryChildAParallelRoundWaitsOn()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var first = AgentRunId.Create();
        var second = AgentRunId.Create();
        var third = AgentRunId.Create();
        var checkpoint = new ToolCallCheckpoint(
            [new ToolCallCheckpointEntry("c1", "delegate_to_a", "{}"), new ToolCallCheckpointEntry("c2", "delegate_to_b", "{}"), new ToolCallCheckpointEntry("c3", "delegate_to_c", "{}")],
            [new ToolCallCheckpointResult("c3", "delegate_to_c", "Report of c", IsError: false)],
            WaitingForDelegation: new ToolCallDelegationWait("c1", first))
        {
            SiblingDelegations = [new ToolCallDelegationWait("c2", second)]
        };

        await store.SetToolCallCheckpointAsync(run.Id, checkpoint, TestContext.Current.CancellationToken);
        var loaded = (await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken))!.ToolCallCheckpoint!;

        Assert.Equal(first, loaded.WaitingForDelegation!.ChildRunId);
        var sibling = Assert.Single(loaded.SiblingDelegations!);
        Assert.Equal("c2", sibling.CallId);
        Assert.Equal(second, sibling.ChildRunId);
        Assert.Equal(["c1", "c2"], loaded.AllDelegationWaits().Select(wait => wait.CallId).ToArray());
        Assert.Equal("Report of c", Assert.Single(loaded.CompletedCalls).Response);

        // The wait narrows as children finish: the next sibling becomes the first and the list goes away.
        await store.SetToolCallCheckpointAsync(
            run.Id,
            loaded with { WaitingForDelegation = sibling, SiblingDelegations = null },
            TestContext.Current.CancellationToken);
        var narrowed = (await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken))!.ToolCallCheckpoint!;
        Assert.Equal(second, narrowed.WaitingForDelegation!.ChildRunId);
        Assert.Null(narrowed.SiblingDelegations);
        Assert.NotEqual(third, narrowed.WaitingForDelegation.ChildRunId);
    }

    [Fact]
    public async Task SetToolCallCheckpointAsync_RoundTripsThePausedTranscriptAndSurvivesTheDecision()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        // A transcript is a JSON document with quotes, escapes, non-ASCII text and a large body.
        var transcript = "[{\"role\":\"assistant\",\"contents\":[{\"$type\":\"reasoning\",\"text\":\"café \\\"quoted\\\" \n line\",\"protectedData\":\"sig+/==\"}]},{\"pad\":\""
            + new string('x', 200_000) + "\"}]";
        var checkpoint = new ToolCallCheckpoint(
            [new ToolCallCheckpointEntry("call-1", "Tool", "{}")],
            [],
            WaitingForApprovalCallId: "call-1",
            TranscriptJson: transcript);

        await store.SetToolCallCheckpointAsync(run.Id, checkpoint, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(transcript, loaded!.ToolCallCheckpoint!.TranscriptJson);

        // Recording the decision changes only the decision fields: the transcript is still there.
        Assert.True(await store.TryDecideToolCallAsync(run.Id, run.TenantId, "call-1", approved: true, cancellationToken: TestContext.Current.CancellationToken));
        var decided = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(transcript, decided!.ToolCallCheckpoint!.TranscriptJson);
        Assert.True(decided.ToolCallCheckpoint.ApprovalGranted);

        await store.SetToolCallCheckpointAsync(run.Id, decided.ToolCallCheckpoint with { TranscriptJson = null }, TestContext.Current.CancellationToken);
        Assert.Null((await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken))!.ToolCallCheckpoint!.TranscriptJson);
    }

    [Fact]
    public async Task GetAsync_ForARunStoredWithoutDelegationFields_ReturnsATopLevelRun()
    {
        var store = RequireStore();
        var run = NewRun();

        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Null(loaded!.ParentRunId);
        Assert.Null(loaded.RootRunId);
        Assert.Equal(0, loaded.DelegationDepth);
        Assert.Empty(loaded.DelegationChain);
        Assert.Null(loaded.ParentChatClientName);
        Assert.Null(loaded.ParentModelId);
    }

    [Fact]
    public async Task SetToolCallCheckpointAsync_RoundTripsTheCliPauseFieldsAndTheDecisionKeepsThem()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var run = NewRun();
        await store.CreateAsync(run, ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, ct);
        var approvalId = Guid.NewGuid();
        var callId = approvalId.ToString("D");
        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint(
            [new ToolCallCheckpointEntry(callId, "workspace_write_file", "{}")], [],
            WaitingForApprovalCallId: callId, CliApprovalId: approvalId, CliPauseCount: 2), ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.WaitingForApproval, ct);

        Assert.True(await store.TryDecideToolCallAsync(run.Id, run.TenantId, callId, true, null, ct));
        var checkpoint = (await store.GetAsync(run.Id, run.TenantId, ct))!.ToolCallCheckpoint!;

        Assert.Equal(approvalId, checkpoint.CliApprovalId);
        Assert.Equal(2, checkpoint.CliPauseCount);
        Assert.Equal(true, checkpoint.ApprovalGranted);
        Assert.Equal(callId, checkpoint.WaitingForApprovalCallId);
    }
    [Fact]
    public async Task CreateAsync_ThenGetAsync_RoundTripsTheAgentNameAndTheInputPreview()
    {
        var store = RequireStore();
        var run = NewRun() with { AgentName = "Triage agent", InputPreview = "Where is my order 4711?" };

        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);

        Assert.Equal("Triage agent", loaded!.AgentName);
        Assert.Equal("Where is my order 4711?", loaded.InputPreview);
        Assert.False(loaded.HadApproval);
    }

    [Fact]
    public async Task SetToolCallCheckpointAsync_MarksTheRunAsHavingHadAnApprovalForGood()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var run = NewRun() with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, ct);

        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint([], []), ct);
        Assert.False((await store.GetAsync(run.Id, run.TenantId, ct))!.HadApproval);

        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint([], [], WaitingForApprovalCallId: "call-1"), ct);
        Assert.True((await store.GetAsync(run.Id, run.TenantId, ct))!.HadApproval);

        await store.SetToolCallCheckpointAsync(run.Id, null, ct);
        Assert.True((await store.GetAsync(run.Id, run.TenantId, ct))!.HadApproval);
    }

    // ---------- SearchAsync (the run history) ----------

    private static AgentRun Named(
        string tenant, string owner, DateTimeOffset createdAt, string agentName, string preview, AgentId? agent = null, AgentRunId? parent = null)
        => NewRun(tenant, owner, createdAt, parent) with
        {
            AgentId = agent ?? new AgentId(Guid.NewGuid()),
            AgentName = agentName,
            InputPreview = preview
        };

    [Fact]
    public async Task SearchAsync_ListsEveryRunOfTheTenantNewestFirst_IncludingChildren_AndNeverAnotherTenant()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var root = Named(tenant, "u1", now.AddMinutes(-1), "A", "first");
        var child = Named(tenant, "u1", now.AddMinutes(-2), "B", "child", parent: root.Id);
        var oldest = Named(tenant, "u2", now.AddMinutes(-3), "A", "third");
        foreach (var run in new[] { oldest, root, child }) await store.CreateAsync(run, ct);
        await store.CreateAsync(Named($"other-{tenant}", "u1", now, "A", "elsewhere"), ct);

        var page = await store.SearchAsync(new RunSearchQuery(tenant), ct);

        Assert.Equal([root.Id, child.Id, oldest.Id], page.Items.Select(run => run.Id));
        Assert.Null(page.Next);
        Assert.Null(page.Count);

        var topLevel = await store.SearchAsync(new RunSearchQuery(tenant) { IncludeChildren = false }, ct);
        Assert.Equal([root.Id, oldest.Id], topLevel.Items.Select(run => run.Id));
    }

    [Fact]
    public async Task SearchAsync_EveryFilterNarrowsTheSetAndTheFiltersCombine()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var agentOne = new AgentId(Guid.NewGuid());
        var one = Named(tenant, "u1", now.AddMinutes(-10), "Billing agent", "Invoice 100% paid_in_full", agentOne) with
        {
            SessionId = "s-1", ResolvedChatClientName = "openrouter", ResolvedModelId = "m-1", State = AgentRunState.Completed
        };
        var two = Named(tenant, "u2", now.AddMinutes(-20), "Support agent", "Reset my password please") with
        {
            SessionId = "s-2", ResolvedChatClientName = "local-echo", ResolvedModelId = "m-2", State = AgentRunState.Failed
        };
        var three = Named(tenant, "u1", now.AddMinutes(-30), "Billing agent", "Another invoice question", agentOne) with
        {
            SessionId = "s-1", ResolvedChatClientName = "openrouter", ResolvedModelId = "m-1", State = AgentRunState.Running
        };
        var bare = NewRun(tenant, "u3", now.AddMinutes(-40)); // an old run: no name, no preview
        foreach (var run in new[] { one, two, three, bare }) await store.CreateAsync(run, ct);

        async Task<AgentRunId[]> Ids(Func<RunSearchQuery, RunSearchQuery> shape)
            => (await store.SearchAsync(shape(new RunSearchQuery(tenant)), ct)).Items.Select(run => run.Id).ToArray();

        Assert.Equal([one.Id, three.Id], await Ids(q => q with { OwnerUserId = "u1" }));
        Assert.Equal([one.Id, three.Id], await Ids(q => q with { AgentId = agentOne.Value }));
        Assert.Equal([one.Id, three.Id], await Ids(q => q with { AgentName = "Billing agent" }));
        Assert.Equal([two.Id], await Ids(q => q with { AgentName = " Support agent " }));
        Assert.Empty(await Ids(q => q with { AgentName = "billing agent" })); // the stored name matches exactly
        Assert.Equal([two.Id, three.Id], await Ids(q => q with { States = [AgentRunState.Failed, AgentRunState.Running] }));
        Assert.Equal([one.Id, two.Id], await Ids(q => q with { CreatedFrom = now.AddMinutes(-25), CreatedTo = now }));
        Assert.Equal([two.Id], await Ids(q => q with { CreatedFrom = two.CreatedAt, CreatedTo = one.CreatedAt.AddMinutes(-5) }));
        Assert.Equal([one.Id, three.Id], await Ids(q => q with { SessionId = "s-1" }));
        Assert.Equal([two.Id], await Ids(q => q with { Provider = "local-echo" }));
        Assert.Equal([one.Id, three.Id], await Ids(q => q with { Model = "m-1" }));
        Assert.Equal([one.Id], await Ids(q => q with { OwnerUserId = "u1", States = [AgentRunState.Completed], Provider = "openrouter" }));
        Assert.Empty(await Ids(q => q with { OwnerUserId = "u2", AgentId = agentOne.Value }));
    }

    [Fact]
    public async Task ThePermissionCeiling_IsStoredAsGiven_AndNoCeilingStaysNull()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = "ceiling-" + Guid.NewGuid().ToString("N");
        var narrowed = NewRun() with { TenantId = tenant, PermissionCeiling = ["marketing.read"] };
        var nothing = NewRun() with { TenantId = tenant, PermissionCeiling = [] };
        var free = NewRun() with { TenantId = tenant };
        foreach (var run in new[] { narrowed, nothing, free }) await store.CreateAsync(run, ct);
        await store.UpdateStateAsync(narrowed.Id, AgentRunState.Queued, ct);

        Assert.Equal(["marketing.read"], (await store.GetAsync(narrowed.Id, tenant, ct))!.PermissionCeiling);
        Assert.Empty((await store.GetAsync(nothing.Id, tenant, ct))!.PermissionCeiling!);
        Assert.Null((await store.GetAsync(free.Id, tenant, ct))!.PermissionCeiling);
    }

    [Fact]
    public async Task TryNarrowPermissionCeilingAsync_OnlyNarrows_AndOnlyInTheTenant()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = "narrow-" + Guid.NewGuid().ToString("N");
        var run = NewRun() with { TenantId = tenant };
        await store.CreateAsync(run, ct);

        Assert.True(await store.TryNarrowPermissionCeilingAsync(run.Id, "another-" + tenant, [], ct));
        Assert.Null((await store.GetAsync(run.Id, tenant, ct))!.PermissionCeiling);

        Assert.True(await store.TryNarrowPermissionCeilingAsync(run.Id, tenant, ["marketing.read", "mail.send"], ct));
        Assert.Equal(["marketing.read", "mail.send"], (await store.GetAsync(run.Id, tenant, ct))!.PermissionCeiling);

        await store.TryNarrowPermissionCeilingAsync(run.Id, tenant, ["mail.send", "other"], ct);
        Assert.Equal(["mail.send"], (await store.GetAsync(run.Id, tenant, ct))!.PermissionCeiling);

        await store.TryNarrowPermissionCeilingAsync(run.Id, tenant, ["other"], ct);
        await store.TryNarrowPermissionCeilingAsync(run.Id, tenant, ["mail.send"], ct);
        Assert.Empty((await store.GetAsync(run.Id, tenant, ct))!.PermissionCeiling!);
    }

    [Fact]
    public async Task SearchAsync_FiltersByTheBrandARunWasCreatedWithOrGivenLater()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = "brand-" + Guid.NewGuid().ToString("N");
        var created = NewRun() with { TenantId = tenant, BrandId = "acme" };
        var later = NewRun() with { TenantId = tenant };
        var other = NewRun() with { TenantId = tenant, BrandId = "other" };
        foreach (var run in new[] { created, later, other }) await store.CreateAsync(run, ct);

        await store.SetBrandAsync(later.Id, "acme", ct);

        var page = await store.SearchAsync(new RunSearchQuery(tenant) { BrandId = "acme" }, ct);
        Assert.Equal(new[] { created.Id, later.Id }.OrderBy(id => id.Value), page.Items.Select(run => run.Id).OrderBy(id => id.Value));
        Assert.All(page.Items, run => Assert.Equal("acme", run.BrandId));
    }

    [Fact]
    public async Task SearchAsync_TextIsACaseInsensitiveLiteralContainsOverThePreview()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var percent = Named(tenant, "u", now.AddMinutes(-1), "A", "Invoice 100% paid_in_full");
        var plain = Named(tenant, "u", now.AddMinutes(-2), "A", "A 1000 dollar INVOICE");
        var dot = Named(tenant, "u", now.AddMinutes(-3), "A", "Version 1.2 (beta) [x]");
        var none = NewRun(tenant, "u", now.AddMinutes(-4));
        foreach (var run in new[] { percent, plain, dot, none }) await store.CreateAsync(run, ct);

        async Task<AgentRunId[]> Find(string text)
            => (await store.SearchAsync(new RunSearchQuery(tenant) { Text = text }, ct)).Items.Select(run => run.Id).ToArray();

        Assert.Equal([percent.Id, plain.Id], await Find("invoice"));
        Assert.Equal([percent.Id], await Find("100%"));
        Assert.Equal([percent.Id], await Find("paid_in"));
        Assert.Empty(await Find("100_"));
        Assert.Equal([dot.Id], await Find("1.2 (beta)"));
        Assert.Equal([dot.Id], await Find("[x]"));
        Assert.Empty(await Find(".*"));
        Assert.Empty(await Find("zzz-not-there"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await Find("a"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await Find(new string('x', 101)));
    }

    [Fact]
    public async Task SearchAsync_KeysetPagingReturnsEveryRunOnceAndInOrder_EvenWithEqualTimes_AndWhenRunsArriveBetweenPages()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        var runs = new List<AgentRun>();
        for (var index = 0; index < 11; index++)
        {
            // Pairs share a creation time so the run id has to break the tie.
            runs.Add(Named(tenant, "u", now.AddMinutes(index / 2), "A", $"run {index}"));
        }

        foreach (var run in runs) await store.CreateAsync(run, ct);

        var seen = new List<AgentRun>();
        var query = new RunSearchQuery(tenant) { Limit = 3 };
        var pages = 0;
        for (;;)
        {
            var page = await store.SearchAsync(query, ct);
            seen.AddRange(page.Items);
            pages++;
            if (pages == 1)
            {
                // Newer runs arrive after the first page: they sort before it, so no later page repeats or skips an existing run.
                await store.CreateAsync(Named(tenant, "u", DateTimeOffset.UtcNow, "A", "late 1"), ct);
                await store.CreateAsync(Named(tenant, "u", DateTimeOffset.UtcNow.AddSeconds(1), "A", "late 2"), ct);
            }

            Assert.Equal(page.Next is not null, page.HasMore);
            if (page.Next is null) break;
            Assert.Equal(3, page.Items.Count);
            query = query with { Cursor = page.Next };
        }

        Assert.Equal(4, pages);
        Assert.Equal(11, seen.Select(run => run.Id).Distinct().Count());
        Assert.Equal(runs.Select(run => run.Id.Value).Order(), seen.Select(run => run.Id.Value).Order());
        Assert.Equal(seen.OrderByDescending(run => run.CreatedAt).Select(run => run.CreatedAt), seen.Select(run => run.CreatedAt));
    }

    [Fact]
    public async Task SearchAsync_SortsOldestFirstAndLongestFirst_AndPagesEachOrderWithoutGapsOrRepeats()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        AgentRun Ended(int minute, int seconds, string name) => Named(tenant, "u", now.AddMinutes(minute), "A", name) with
        {
            State = AgentRunState.Completed,
            StartedAt = now.AddMinutes(minute),
            CompletedAt = now.AddMinutes(minute).AddSeconds(seconds)
        };

        var shortest = Ended(1, 5, "short");
        var longest = Ended(2, 60, "long");
        var middle = Ended(3, 20, "middle");
        var tied = Ended(4, 20, "tied"); // the same duration as `middle`: the creation time breaks the tie
        var running = Named(tenant, "u", now.AddMinutes(5), "A", "running") with { State = AgentRunState.Running };
        foreach (var run in new[] { shortest, longest, middle, tied, running }) await store.CreateAsync(run, ct);

        var oldest = await store.SearchAsync(new RunSearchQuery(tenant) { Sort = RunSearchSort.CreatedAsc }, ct);
        Assert.Equal([shortest.Id, longest.Id, middle.Id, tied.Id, running.Id], oldest.Items.Select(run => run.Id));

        var byDuration = await store.SearchAsync(new RunSearchQuery(tenant) { Sort = RunSearchSort.DurationDesc }, ct);
        Assert.Equal([longest.Id, tied.Id, middle.Id, shortest.Id, running.Id], byDuration.Items.Select(run => run.Id)); // a run that has not ended is last

        foreach (var sort in new[] { RunSearchSort.CreatedAsc, RunSearchSort.CreatedDesc, RunSearchSort.DurationDesc })
        {
            var expected = (await store.SearchAsync(new RunSearchQuery(tenant) { Sort = sort }, ct)).Items.Select(run => run.Id).ToArray();
            var paged = new List<AgentRunId>();
            var query = new RunSearchQuery(tenant) { Sort = sort, Limit = 2 };
            for (;;)
            {
                var page = await store.SearchAsync(query, ct);
                paged.AddRange(page.Items.Select(run => run.Id));
                if (page.Next is null) break;
                query = query with { Cursor = page.Next };
            }

            Assert.Equal(expected, paged);
        }
    }

    [Fact]
    public async Task SearchAsync_RefusesACursorMadeForAnotherSortAndAnInvertedPeriod()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        await store.CreateAsync(Named(tenant, "u", DateTimeOffset.UtcNow, "A", "x"), ct);

        var cursor = new RunSearchCursor(RunSearchSort.CreatedDesc, DateTimeOffset.UtcNow.UtcTicks, Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.SearchAsync(new RunSearchQuery(tenant) { Sort = RunSearchSort.CreatedAsc, Cursor = cursor }, ct));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.SearchAsync(new RunSearchQuery(tenant) { CreatedFrom = DateTimeOffset.UtcNow, CreatedTo = DateTimeOffset.UtcNow.AddHours(-1) }, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.SearchAsync(new RunSearchQuery(tenant) { Limit = 101 }, ct));
    }

    [Fact]
    public async Task SearchAsync_CountsExactlyOrApproximatelyAndOnlyWhenAsked()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 7; index++) await store.CreateAsync(Named(tenant, index < 5 ? "u1" : "u2", now.AddMinutes(-index), "A", "x"), ct);
        await store.CreateAsync(Named($"other-{tenant}", "u1", now, "A", "x"), ct);

        var none = await store.SearchAsync(new RunSearchQuery(tenant) { Limit = 2 }, ct);
        var exact = await store.SearchAsync(new RunSearchQuery(tenant) { Limit = 2, Count = RunCountMode.Exact, OwnerUserId = "u1" }, ct);
        var estimate = await store.SearchAsync(new RunSearchQuery(tenant) { Limit = 2, Count = RunCountMode.Estimate }, ct);

        Assert.Null(none.Count);
        Assert.Equal(new RunCount(5, false, false), exact.Count);
        Assert.Equal(2, exact.Items.Count);
        Assert.Equal(new RunCount(7, false, true), estimate.Count); // this tenant only, never the collection
    }

    [Fact]
    public async Task GetFilterChoicesAsync_GroupsAgentsAndOwnersByRunCount_WithinTheTenantAndTheWindow()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var billing = new AgentId(Guid.NewGuid());
        var support = new AgentId(Guid.NewGuid());
        var old = Named(tenant, "u3", now.AddDays(-40), "Billing agent", "old", billing);
        foreach (var run in new[]
                 {
                     Named(tenant, "u1", now.AddMinutes(-1), "Billing agent", "a", billing),
                     Named(tenant, "u1", now.AddMinutes(-2), "Billing agent", "b", billing),
                     Named(tenant, "u2", now.AddMinutes(-3), "Support agent", "c", support),
                     NewRun(tenant, "u2", now.AddMinutes(-4)), // an old run without a name
                     old
                 })
        {
            await store.CreateAsync(run, ct);
        }

        await store.CreateAsync(Named($"other-{tenant}", "u9", now, "Billing agent", "x", billing), ct);

        var all = await store.GetFilterChoicesAsync(new RunFilterChoicesQuery(tenant), ct);
        Assert.Equal(billing.Value, all.Agents[0].AgentId);
        Assert.Equal("Billing agent", all.Agents[0].AgentName);
        Assert.Equal(3, all.Agents[0].Runs);
        Assert.Equal(3, all.Agents.Count);
        Assert.Contains(all.Agents, choice => choice.AgentId == support.Value && choice.Runs == 1);
        Assert.Contains(all.Agents, choice => choice.AgentName is null && choice.Runs == 1);
        Assert.Equal(["u1", "u2", "u3"], all.Owners.Select(owner => owner.UserId).Order());
        Assert.Equal(2, all.Owners.Single(owner => owner.UserId == "u1").Runs);
        Assert.False(all.AgentsTruncated);

        var windowed = await store.GetFilterChoicesAsync(new RunFilterChoicesQuery(tenant) { CreatedFrom = now.AddDays(-1) }, ct);
        Assert.Equal(2, windowed.Agents.Single(choice => choice.AgentId == billing.Value).Runs);
        Assert.DoesNotContain(windowed.Owners, owner => owner.UserId == "u3");

        var prefixed = await store.GetFilterChoicesAsync(new RunFilterChoicesQuery(tenant) { AgentNamePrefix = "supp" }, ct);
        Assert.Equal([support.Value], prefixed.Agents.Select(choice => choice.AgentId));

        var oneOwner = await store.GetFilterChoicesAsync(new RunFilterChoicesQuery(tenant) { OwnerUserIds = ["u2"] }, ct);
        Assert.Equal(["u2"], oneOwner.Owners.Select(owner => owner.UserId));

        var capped = await store.GetFilterChoicesAsync(new RunFilterChoicesQuery(tenant) { Top = 1 }, ct);
        Assert.Single(capped.Agents);
        Assert.True(capped.AgentsTruncated);
        Assert.True(capped.OwnersTruncated);
    }

    [Fact]
    public async Task CountChildRunsAsync_GroupsTheDirectChildrenOfEachParent_PerTenant()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var parentA = Named(tenant, "u", now, "A", "a");
        var parentB = Named(tenant, "u", now, "B", "b");
        var lonely = Named(tenant, "u", now, "C", "c");
        foreach (var run in new[] { parentA, parentB, lonely }) await store.CreateAsync(run, ct);
        await store.CreateAsync(Named(tenant, "u", now, "D", "d", parent: parentA.Id), ct);
        await store.CreateAsync(Named(tenant, "u", now, "D", "d", parent: parentA.Id), ct);
        await store.CreateAsync(Named(tenant, "u", now, "D", "d", parent: parentB.Id), ct);
        await store.CreateAsync(Named($"other-{tenant}", "u", now, "D", "d", parent: parentB.Id), ct);

        var counts = await store.CountChildRunsAsync(tenant, [parentA.Id, parentB.Id, lonely.Id], ct);

        Assert.Equal(2, counts[parentA.Id.Value]);
        Assert.Equal(1, counts[parentB.Id.Value]);
        Assert.False(counts.ContainsKey(lonely.Id.Value));
        Assert.Empty(await store.CountChildRunsAsync(tenant, [], ct));
    }

    [Fact]
    public async Task ListByStateAsync_IsTenantScoped_FiltersByStateAndOptionalOwner_IncludesChildRuns_AndPages()
    {
        var store = RequireStore();
        var tenantId = $"tenant-{Guid.NewGuid():N}";
        var ownerId = $"owner-{Guid.NewGuid():N}";
        var otherOwner = $"other-{ownerId}";
        var timestamp = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        var root = NewRun(tenantId, ownerId, timestamp) with { State = AgentRunState.WaitingForApproval };
        var child = NewRun(tenantId, ownerId, timestamp.AddMinutes(-1), parent: root.Id) with { State = AgentRunState.WaitingForApproval };
        var theirs = NewRun(tenantId, otherOwner, timestamp.AddMinutes(-2)) with { State = AgentRunState.WaitingForApproval };
        foreach (var run in new[] { root, child, theirs })
        {
            await store.CreateAsync(run, ct);
        }

        await store.CreateAsync(NewRun(tenantId, ownerId, timestamp) with { State = AgentRunState.Running }, ct);
        await store.CreateAsync(NewRun($"other-{tenantId}", ownerId, timestamp) with { State = AgentRunState.WaitingForApproval }, ct);

        var all = await store.ListByStateAsync(tenantId, AgentRunState.WaitingForApproval, null, 10, cancellationToken: ct);
        var mine = await store.ListByStateAsync(tenantId, AgentRunState.WaitingForApproval, ownerId, 10, cancellationToken: ct);
        var page = await store.ListByStateAsync(tenantId, AgentRunState.WaitingForApproval, null, 1, 1, ct);

        Assert.Equal([root.Id, child.Id, theirs.Id], all.Select(run => run.Id));
        Assert.Equal([root.Id, child.Id], mine.Select(run => run.Id));
        Assert.Equal([child.Id], page.Select(run => run.Id));
        Assert.Empty(await store.ListByStateAsync(tenantId, AgentRunState.Completed, null, 10, cancellationToken: ct));
    }

    [Fact]
    public async Task TryRecordUserQuestionResponseAsync_KeepsTheFirstResponseOfTheWaitingCallOnly()
    {
        var store = RequireStore();
        if (!store.SupportsUserQuestions)
        {
            Assert.Skip("The store does not support user questions.");
        }

        var ct = TestContext.Current.CancellationToken;
        var run = NewRun() with { State = AgentRunState.WaitingForInput, AllowsUserQuestions = true };
        await store.CreateAsync(run, ct);
        var questions = new[] { new UserQuestion("Format", "Which one?", false, [new("A", "first"), new("B", null)]) };
        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint(
            [new ToolCallCheckpointEntry("call-1", UserQuestionTool.Name, "{}")], [])
        {
            UserQuestion = new PendingUserQuestion("call-1", questions, DateTimeOffset.UtcNow.AddHours(1))
        }, ct);
        var answer = new UserQuestionResponse(UserQuestionStatus.Answered, [new UserQuestionAnswer(["A"], null)]);
        var dismissal = new UserQuestionResponse(UserQuestionStatus.Dismissed, []);

        Assert.False(await store.TryRecordUserQuestionResponseAsync(run.Id, "another-tenant", "call-1", answer, ct));
        Assert.False(await store.TryRecordUserQuestionResponseAsync(run.Id, run.TenantId, "call-2", answer, ct));
        Assert.False(await store.TryDecideToolCallAsync(run.Id, run.TenantId, "call-1", approved: true, cancellationToken: ct));
        Assert.True(await store.TryRecordUserQuestionResponseAsync(run.Id, run.TenantId, "call-1", answer, ct));
        Assert.False(await store.TryRecordUserQuestionResponseAsync(run.Id, run.TenantId, "call-1", dismissal, ct));

        var loaded = (await store.GetAsync(run.Id, run.TenantId, ct))!;
        Assert.Equal(AgentRunState.WaitingForInput, loaded.State);
        Assert.True(loaded.AllowsUserQuestions);
        var pending = loaded.ToolCallCheckpoint!.UserQuestion!;
        Assert.Equal(UserQuestionStatus.Answered, pending.Response!.Status);
        Assert.Equal("A", Assert.Single(Assert.Single(pending.Response.Answers).Selected));
        Assert.Equal("first", pending.Questions[0].Options[0].Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryRecordToolCallDecisionAsync_WritesTheDecisionWithItsApproverAndStatementsOnce(bool approved)
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var run = NewRun() with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, ct);
        await store.SetToolCallCheckpointAsync(run.Id, WaitingFor("call-1") with { ApprovalTermsHash = "hash" }, ct);
        var decision = new ToolCallDecision(approved, "approver-1")
        {
            Reason = approved ? null : "not this one",
            Values = approved ? new Dictionary<string, string> { ["rightsConfirmed"] = "true" } : null
        };
        var late = new ToolCallDecision(!approved, "approver-2");

        Assert.False(await store.TryRecordToolCallDecisionAsync(run.Id, "another-tenant", "call-1", decision, ct));
        Assert.False(await store.TryRecordToolCallDecisionAsync(run.Id, run.TenantId, "call-2", decision, ct));
        Assert.True(await store.TryRecordToolCallDecisionAsync(run.Id, run.TenantId, "call-1", decision, ct));
        Assert.False(await store.TryRecordToolCallDecisionAsync(run.Id, run.TenantId, "call-1", late, ct));

        var checkpoint = (await store.GetAsync(run.Id, run.TenantId, ct))!.ToolCallCheckpoint!;
        Assert.Equal(approved, checkpoint.ApprovalGranted);
        Assert.Equal(decision.Reason, checkpoint.ApprovalReason);
        Assert.Equal("approver-1", checkpoint.ApprovalDecidedBy);
        Assert.Equal(decision.Values, checkpoint.ApprovalValues);
        Assert.Equal("hash", checkpoint.ApprovalTermsHash);
    }

    [Fact]
    public async Task ConcurrentDecisionsAndResponses_AreRecordedExactlyOnce()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var run = NewRun() with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, ct);
        await store.SetToolCallCheckpointAsync(run.Id, WaitingFor("call-1"), ct);

        var decisions = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
            (Approver: $"approver-{i}", Won: await store.TryRecordToolCallDecisionAsync(
                run.Id, run.TenantId, "call-1", new ToolCallDecision(i % 2 == 0, $"approver-{i}"), ct)), ct)));

        var winner = Assert.Single(decisions, decision => decision.Won);
        Assert.Equal(winner.Approver, (await store.GetAsync(run.Id, run.TenantId, ct))!.ToolCallCheckpoint!.ApprovalDecidedBy);

        if (!store.SupportsUserQuestions)
        {
            return;
        }

        var asking = NewRun() with { State = AgentRunState.WaitingForInput, AllowsUserQuestions = true };
        await store.CreateAsync(asking, ct);
        await store.SetToolCallCheckpointAsync(asking.Id, new ToolCallCheckpoint(
            [new ToolCallCheckpointEntry("call-1", UserQuestionTool.Name, "{}")], [])
        {
            UserQuestion = new PendingUserQuestion("call-1", [new UserQuestion("Format", "Which one?", false, [new("A", null)])], DateTimeOffset.UtcNow.AddHours(1))
        }, ct);

        var responses = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
            await store.TryRecordUserQuestionResponseAsync(
                asking.Id, asking.TenantId, "call-1", new UserQuestionResponse(UserQuestionStatus.Dismissed, []), ct), ct)));

        Assert.Single(responses, won => won);
    }

    private static ToolCallCheckpoint WaitingFor(string callId)
        => new([new ToolCallCheckpointEntry(callId, "Tool", "{}")], [], WaitingForApprovalCallId: callId);

    [Fact]
    public async Task CountPendingApprovals_CountsOnlyRunsWaitingForACallThatIsNotDecided()
    {
        var store = RequireStore();
        var tenantId = $"tenant-{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var waiting = NewRun(tenantId, "u", now) with { State = AgentRunState.WaitingForApproval };
        var child = NewRun(tenantId, "u", now.AddMinutes(-1), parent: waiting.Id) with { State = AgentRunState.WaitingForApproval };
        var decided = NewRun(tenantId, "u", now.AddMinutes(-2)) with { State = AgentRunState.WaitingForApproval };
        var noCheckpoint = NewRun(tenantId, "u", now.AddMinutes(-3)) with { State = AgentRunState.WaitingForApproval };
        var wrongState = NewRun(tenantId, "u", now.AddMinutes(-4)) with { State = AgentRunState.Running };
        foreach (var run in new[] { waiting, child, decided, noCheckpoint, wrongState })
        {
            await store.CreateAsync(run, ct);
        }

        await store.SetToolCallCheckpointAsync(waiting.Id, WaitingFor("call-1"), ct);
        await store.SetToolCallCheckpointAsync(child.Id, WaitingFor("call-2"), ct);
        await store.SetToolCallCheckpointAsync(decided.Id, WaitingFor("call-3"), ct);
        await store.SetToolCallCheckpointAsync(wrongState.Id, WaitingFor("call-4"), ct);
        Assert.True(await store.TryDecideToolCallAsync(decided.Id, tenantId, "call-3", approved: true, cancellationToken: ct));

        Assert.Equal(2, await store.CountPendingApprovalsAsync(tenantId, ct));

        // Deciding one more takes it out of the count.
        Assert.True(await store.TryDecideToolCallAsync(child.Id, tenantId, "call-2", approved: false, cancellationToken: ct));
        Assert.Equal(1, await store.CountPendingApprovalsAsync(tenantId, ct));
    }

    [Fact]
    public async Task CountPendingApprovals_IgnoresOtherTenantsAndIsZeroForAnEmptyOne()
    {
        var store = RequireStore();
        var mine = $"tenant-{Guid.NewGuid():N}";
        var theirs = $"other-{mine}";
        var ct = TestContext.Current.CancellationToken;
        var run = NewRun(theirs, "u", DateTimeOffset.UtcNow) with { State = AgentRunState.WaitingForApproval };
        await store.CreateAsync(run, ct);
        await store.SetToolCallCheckpointAsync(run.Id, WaitingFor("call-1"), ct);

        Assert.Equal(0, await store.CountPendingApprovalsAsync(mine, ct));
        Assert.Equal(1, await store.CountPendingApprovalsAsync(theirs, ct));
    }

    [Fact]
    public async Task CountPendingApprovals_EqualsTheInboxTotalForTheSameData()
    {
        var store = RequireStore();
        var tenantId = $"tenant-{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 4; index++)
        {
            var run = NewRun(tenantId, "u", now.AddMinutes(-index)) with { State = AgentRunState.WaitingForApproval };
            await store.CreateAsync(run, ct);
            if (index != 3)
            {
                await store.SetToolCallCheckpointAsync(run.Id, WaitingFor($"call-{index}"), ct);
            }

            if (index == 1)
            {
                Assert.True(await store.TryDecideToolCallAsync(run.Id, tenantId, $"call-{index}", approved: true, cancellationToken: ct));
            }
        }

        // The inbox lists the waiting runs and drops those that have no waiting call or whose call is decided.
        var inbox = (await store.ListByStateAsync(tenantId, AgentRunState.WaitingForApproval, null, 500, cancellationToken: ct))
            .Count(run => run.ToolCallCheckpoint is { WaitingForApprovalCallId: not null, ApprovalGranted: null });

        Assert.Equal(2, inbox);
        Assert.Equal(inbox, await store.CountPendingApprovalsAsync(tenantId, ct));
    }

    [Fact]
    public async Task TryRecordHeartbeatAsync_WithALowerToken_IsRefusedAndChangesNothing()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.Running };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        var first = DateTimeOffset.UtcNow.AddMinutes(-2);
        Assert.True(await store.TryRecordHeartbeatAsync(run.Id, first, fencingToken: 4, TestContext.Current.CancellationToken));

        var accepted = await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 3, TestContext.Current.CancellationToken);

        Assert.False(accepted);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(4, loaded!.FencingToken);
        Assert.Equal(first.ToUnixTimeMilliseconds(), loaded.LastHeartbeatAt!.Value.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task TryRecordHeartbeatAsync_WithAHigherOrEqualToken_IsAcceptedAndRaisesTheToken()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.Running };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        Assert.True(await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 2, TestContext.Current.CancellationToken));
        Assert.True(await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 2, TestContext.Current.CancellationToken));
        Assert.True(await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 5, TestContext.Current.CancellationToken));

        Assert.Equal(5, (await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken))!.FencingToken);
    }

    [Fact]
    public async Task TryRecordHeartbeatAsync_ForAMissingRun_IsIgnored()
    {
        var store = RequireStore();

        Assert.True(await store.TryRecordHeartbeatAsync(AgentRunId.Create(), DateTimeOffset.UtcNow, fencingToken: 2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryCompleteAsync_WithALowerToken_LeavesTheRunAsItIs()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.Running };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 4, TestContext.Current.CancellationToken);

        var accepted = await store.TryCompleteAsync(
            new RunCompletion(run.Id, AgentRunState.Failed, DateTimeOffset.UtcNow, "stale worker") { FencingToken = 3 },
            TestContext.Current.CancellationToken);

        Assert.False(accepted);
        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Running, loaded!.State);
        Assert.Null(loaded.ErrorMessage);
    }

    [Fact]
    public async Task TryCompleteAsync_WithAHigherToken_EndsTheRunAndShutsOutTheOldHolder()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.Running };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 1, TestContext.Current.CancellationToken);

        Assert.True(await store.TryCompleteAsync(
            new RunCompletion(run.Id, AgentRunState.Failed, DateTimeOffset.UtcNow, "recovered") { FencingToken = 2 },
            TestContext.Current.CancellationToken));

        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Failed, loaded!.State);
        Assert.Equal(2, loaded.FencingToken);
        // The old holder is refused even though the run is already terminal (the fence is judged first).
        Assert.False(await store.TryCompleteAsync(
            new RunCompletion(run.Id, AgentRunState.Completed, DateTimeOffset.UtcNow) { FencingToken = 1 },
            TestContext.Current.CancellationToken));
        Assert.False(await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryCompleteAsync_WithoutAToken_IsNeverRefused()
    {
        var store = RequireStore();
        var run = NewRun() with { State = AgentRunState.Running };
        await store.CreateAsync(run, TestContext.Current.CancellationToken);
        await store.TryRecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow, fencingToken: 4, TestContext.Current.CancellationToken);

        Assert.True(await store.TryCompleteAsync(
            new RunCompletion(run.Id, AgentRunState.Completed, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken));

        var loaded = await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Completed, loaded!.State);
        Assert.Equal(4, loaded.FencingToken);
    }

    [Fact]
    public async Task CreateAsync_ThenGetAsync_RoundTripsTheFencingToken()
    {
        var store = RequireStore();
        var run = NewRun() with { FencingToken = 6 };

        await store.CreateAsync(run, TestContext.Current.CancellationToken);

        Assert.Equal(6, (await store.GetAsync(run.Id, run.TenantId, TestContext.Current.CancellationToken))!.FencingToken);
    }

    [Fact]
    public async Task DeleteBySessionAsync_RemovesTheSessionRunsAndTheirChildrenOnly()
    {
        var store = RequireStore();
        var cancellation = TestContext.Current.CancellationToken;
        var session = Guid.NewGuid().ToString();
        var parent = NewRun() with { SessionId = session };
        var child = NewRun() with { ParentRunId = parent.Id };
        var otherSession = NewRun() with { SessionId = Guid.NewGuid().ToString() };
        var otherTenant = NewRun("tenant-2", "user", DateTimeOffset.UtcNow) with { SessionId = session };
        foreach (var run in new[] { parent, child, otherSession, otherTenant })
        {
            await store.CreateAsync(run, cancellation);
        }

        var removed = await store.DeleteBySessionAsync("tenant-1", session, cancellation);

        Assert.Equal(2, removed);
        Assert.Null(await store.GetAsync(parent.Id, "tenant-1", cancellation));
        Assert.Null(await store.GetAsync(child.Id, "tenant-1", cancellation));
        Assert.NotNull(await store.GetAsync(otherSession.Id, "tenant-1", cancellation));
        Assert.NotNull(await store.GetAsync(otherTenant.Id, "tenant-2", cancellation));
    }

    [Fact]
    public async Task DeleteByRunsAsync_RemovesTheListedRunsAndTheirChildrenOfTheTenantOnly()
    {
        var store = RequireStore();
        var cancellation = TestContext.Current.CancellationToken;
        var session = Guid.NewGuid().ToString();
        var discarded = NewRun() with { SessionId = session };
        var child = NewRun() with { ParentRunId = discarded.Id };
        var kept = NewRun() with { SessionId = session };
        var otherTenant = NewRun("tenant-2", "user", DateTimeOffset.UtcNow) with { SessionId = session };
        foreach (var run in new[] { discarded, child, kept, otherTenant })
        {
            await store.CreateAsync(run, cancellation);
        }

        var removed = await store.DeleteByRunsAsync("tenant-1", [discarded.Id, otherTenant.Id], cancellation);

        Assert.Equal(2, removed);
        Assert.Null(await store.GetAsync(discarded.Id, "tenant-1", cancellation));
        Assert.Null(await store.GetAsync(child.Id, "tenant-1", cancellation));
        Assert.NotNull(await store.GetAsync(kept.Id, "tenant-1", cancellation));
        Assert.NotNull(await store.GetAsync(otherTenant.Id, "tenant-2", cancellation));
    }

    [Fact]
    public async Task DeleteTerminalOlderThanAsync_RemovesOnlyOldFinishedRunsUpToTheBatch()
    {
        var store = RequireStore();
        var cancellation = TestContext.Current.CancellationToken;
        var longAgo = DateTimeOffset.UtcNow.AddYears(-3);
        var finishedOld = NewRun("tenant-ret", "user", longAgo);
        var activeOld = NewRun("tenant-ret", "user", longAgo);
        var finishedRecent = NewRun("tenant-ret", "user", DateTimeOffset.UtcNow);
        foreach (var run in new[] { finishedOld, activeOld, finishedRecent })
        {
            await store.CreateAsync(run, cancellation);
        }

        await store.UpdateStateAsync(finishedOld.Id, AgentRunState.Queued, cancellation);
        await store.UpdateStateAsync(finishedOld.Id, AgentRunState.Running, cancellation);
        await store.UpdateStateAsync(finishedRecent.Id, AgentRunState.Queued, cancellation);
        await store.UpdateStateAsync(finishedRecent.Id, AgentRunState.Running, cancellation);
        await store.CompleteAsync(new RunCompletion(finishedOld.Id, AgentRunState.Completed, longAgo.AddMinutes(1)), cancellation);
        await store.CompleteAsync(new RunCompletion(finishedRecent.Id, AgentRunState.Completed, DateTimeOffset.UtcNow), cancellation);

        var removed = await store.DeleteTerminalOlderThanAsync(DateTimeOffset.UtcNow.AddYears(-1), 100, cancellation);

        Assert.True(removed >= 1);
        Assert.Null(await store.GetAsync(finishedOld.Id, "tenant-ret", cancellation));
        Assert.NotNull(await store.GetAsync(activeOld.Id, "tenant-ret", cancellation));
        Assert.NotNull(await store.GetAsync(finishedRecent.Id, "tenant-ret", cancellation));
    }

    [Fact]
    public async Task DeleteTerminalOlderThanAsync_WithATenant_LeavesTheOtherTenantsAlone()
    {
        var store = RequireStore();
        var cancellation = TestContext.Current.CancellationToken;
        var longAgo = DateTimeOffset.UtcNow.AddYears(-3);
        var mine = NewRun("tenant-ret-a", "user", longAgo);
        var theirs = NewRun("tenant-ret-b", "user", longAgo);
        foreach (var run in new[] { mine, theirs })
        {
            await store.CreateAsync(run, cancellation);
            await store.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellation);
            await store.UpdateStateAsync(run.Id, AgentRunState.Running, cancellation);
            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, longAgo.AddMinutes(1)), cancellation);
        }

        await store.DeleteTerminalOlderThanAsync("tenant-ret-a", DateTimeOffset.UtcNow.AddYears(-1), 100, cancellation);

        Assert.Null(await store.GetAsync(mine.Id, "tenant-ret-a", cancellation));
        Assert.NotNull(await store.GetAsync(theirs.Id, "tenant-ret-b", cancellation));
    }

    private static AgentRun NewRun()
        => new(
            AgentRunId.Create(),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Created,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow);

    private static AgentRun NewRun(
        string tenantId,
        string userId,
        DateTimeOffset createdAt,
        AgentRunId? parent = null)
        => new(
            AgentRunId.Create(),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Created,
            "input",
            tenantId,
            createdAt)
        {
            UserId = userId,
            ParentRunId = parent
        };

    private IRunStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The run store's backing infrastructure is not reachable.");
        }

        return _store!;
    }
}
