using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.ContractTests.Conversations;

/// <summary>
/// Behavioral contract every <see cref="IChatSessionStore"/> / <see cref="IChatMessageStore"/> pair must satisfy:
/// tenant isolation, delete cascade, paging and the history window including the order of messages that share
/// one timestamp. See <c>RunCheckpointStoreContractTests</c> for the subclassing pattern.
/// </summary>
public abstract class ChatStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private (IChatSessionStore Sessions, IChatMessageStore Messages)? _stores;

    protected abstract Task<(IChatSessionStore Sessions, IChatMessageStore Messages)?> CreateStoresAsync();

    protected virtual ValueTask DisposeStoresAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _stores = await CreateStoresAsync();

    public ValueTask DisposeAsync() => DisposeStoresAsync();

    [Fact]
    public async Task DeleteMessagesAsync_RemovesTheListedMessagesOfTheTenantsSessionOnly()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var sessionId = Guid.NewGuid();
        var otherSessionId = Guid.NewGuid();
        var records = Enumerable.Range(0, 3)
            .Select(index => new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, T0.AddSeconds(index)) { TenantId = tenant, Content = $"m{index}" })
            .ToArray();
        var elsewhere = new ChatMessageRecord(Guid.NewGuid(), otherSessionId, ChatRole.User, T0) { TenantId = tenant, Content = "other" };
        foreach (var record in records.Append(elsewhere))
        {
            await messages.AddAsync(record, Ct);
        }

        Assert.Equal(0, await messages.DeleteMessagesAsync(sessionId, NewTenant(), [records[0].Id], Ct));
        var removed = await messages.DeleteMessagesAsync(sessionId, tenant, [records[1].Id, records[2].Id, elsewhere.Id], Ct);

        Assert.Equal(2, removed);
        Assert.Equal(["m0"], (await messages.GetHistoryAsync(sessionId, tenant, 10, Ct)).Select(message => message.Content));
        Assert.Single(await messages.GetHistoryAsync(otherSessionId, tenant, 10, Ct));
    }

    [Fact]
    public async Task List_PagesOfSessionsCreatedInTheSameInstant_RepeatNoneAndSkipNone()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var created = Enumerable.Range(0, 5).Select(_ => new ChatSession(Guid.NewGuid(), tenant, T0, "u1")).ToList();
        foreach (var session in created)
        {
            await sessions.UpsertAsync(session, Ct);
        }

        var seen = new List<Guid>();
        for (var offset = 0; offset < created.Count; offset++)
        {
            var page = await sessions.ListAsync(tenant, limit: 1, offset: offset, cancellationToken: Ct);
            seen.Add(Assert.Single(page).Id);
        }

        Assert.Equal(created.Count, seen.Distinct().Count());
        Assert.Equal(created.Select(session => session.Id).Order(), seen.Order());
        // The same order every time: a second walk returns the same sequence.
        var again = new List<Guid>();
        for (var offset = 0; offset < created.Count; offset++)
        {
            again.Add(Assert.Single(await sessions.ListAsync(tenant, limit: 1, offset: offset, cancellationToken: Ct)).Id);
        }

        Assert.Equal(seen, again);
    }

    [Fact]
    public async Task ListUserPageAsync_WalksOnlyTheUsersSessionsOnce_EvenWhenCreatedInTheSameInstant()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var mine = Enumerable.Range(0, 5).Select(i => new ChatSession(Guid.NewGuid(), tenant, i < 3 ? T0 : T0.AddMinutes(-1), "u1")).ToList();
        foreach (var session in mine.Append(new ChatSession(Guid.NewGuid(), tenant, T0, "u2")).Append(new ChatSession(Guid.NewGuid(), NewTenant(), T0, "u1")))
        {
            await sessions.UpsertAsync(session, Ct);
        }

        var seen = new List<Guid>();
        UsagePageCursor? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await sessions.ListUserPageAsync(tenant, "u1", cursor, 2, Ct);
            if (page.Count == 0) break;
            seen.AddRange(page.Select(session => session.Id));
            cursor = new UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
        }

        Assert.Equal(mine.Select(session => session.Id).Order(), seen.Order());
        Assert.Equal(mine.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task ListState_SplitsTheUsersSessionsIntoPinnedUnpinnedAndArchived()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var mine = Enumerable.Range(0, 4).Select(i => new ChatSession(Guid.NewGuid(), tenant, T0.AddMinutes(i), "u1")).ToList();
        foreach (var session in mine.Append(new ChatSession(Guid.NewGuid(), tenant, T0, "u2")))
        {
            await sessions.UpsertAsync(session, Ct);
        }

        var pinned = await sessions.SetListStateAsync(mine[0].Id, tenant, pinned: true, archived: null, Ct);
        var archived = await sessions.SetListStateAsync(mine[1].Id, tenant, pinned: null, archived: true, Ct);

        Assert.NotNull(pinned!.PinnedAt);
        Assert.NotNull(archived!.ArchivedAt);
        Assert.Null(await sessions.SetListStateAsync(mine[2].Id, NewTenant(), pinned: true, archived: null, Ct));
        Assert.Equal([mine[0].Id], await SectionAsync(sessions, tenant, pinned: true, archived: false));
        Assert.Equal([mine[3].Id, mine[2].Id], await SectionAsync(sessions, tenant, pinned: false, archived: false));
        Assert.Equal([mine[1].Id], await SectionAsync(sessions, tenant, pinned: false, archived: true));
        var after = await sessions.ListUserSectionPageAsync(tenant, "u1", false, false, new UsagePageCursor(mine[3].CreatedAt, mine[3].Id), 10, Ct);
        Assert.Equal([mine[2].Id], after.Select(session => session.Id));
    }

    [Fact]
    public async Task ListState_ArchivingUnpins_AndPinningBringsBack()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1") { Title = "Kept" };
        await sessions.UpsertAsync(session, Ct);
        await sessions.SetListStateAsync(session.Id, tenant, pinned: true, archived: null, Ct);

        var archived = await sessions.SetListStateAsync(session.Id, tenant, pinned: null, archived: true, Ct);
        Assert.Null(archived!.PinnedAt);
        Assert.NotNull(archived.ArchivedAt);

        var restored = await sessions.SetListStateAsync(session.Id, tenant, pinned: true, archived: null, Ct);
        Assert.NotNull(restored!.PinnedAt);
        Assert.Null(restored.ArchivedAt);
        var loaded = await sessions.GetAsync(session.Id, tenant, Ct);
        Assert.NotNull(loaded!.PinnedAt);
        Assert.Null(loaded.ArchivedAt);
        Assert.Equal("Kept", loaded.Title);
    }

    [Fact]
    public async Task AnswerFeedback_IsSetReplacedAndRemovedPerRun()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1") { Title = "Rated" };
        await sessions.UpsertAsync(session, Ct);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        Assert.True(await sessions.SetAnswerFeedbackAsync(session.Id, tenant, first, AnswerFeedback.Up, Ct));
        Assert.True(await sessions.SetAnswerFeedbackAsync(session.Id, tenant, second, AnswerFeedback.Up, Ct));
        Assert.True(await sessions.SetAnswerFeedbackAsync(session.Id, tenant, second, AnswerFeedback.Down, Ct));
        Assert.True(await sessions.SetAnswerFeedbackAsync(session.Id, tenant, first, null, Ct));
        Assert.False(await sessions.SetAnswerFeedbackAsync(session.Id, NewTenant(), first, AnswerFeedback.Up, Ct));

        var loaded = await sessions.GetAsync(session.Id, tenant, Ct);
        Assert.Null(loaded!.FeedbackFor(first));
        Assert.Equal(AnswerFeedback.Down, loaded.FeedbackFor(second));
        Assert.Equal("Rated", loaded.Title);
    }

    private static async Task<Guid[]> SectionAsync(IChatSessionStore sessions, string tenant, bool pinned, bool archived)
        => (await sessions.ListUserSectionPageAsync(tenant, "u1", pinned, archived, null, 10, Ct)).Select(session => session.Id).ToArray();

    [Fact]
    public async Task Upsert_ThenGet_RoundTrips()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1")
        {
            Title = "Title",
            Metadata = new() { ["k"] = "v" },
        };

        await sessions.UpsertAsync(session, Ct);

        var loaded = await sessions.GetAsync(session.Id, tenant, Ct);
        Assert.NotNull(loaded);
        Assert.Equal(session.Id, loaded.Id);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal("u1", loaded.UserId);
        Assert.Equal("Title", loaded.Title);
        Assert.Equal("v", loaded.Metadata["k"]);
        Assert.Equal(T0, loaded.CreatedAt);
    }

    [Fact]
    public async Task Get_WithAnotherTenant_ReturnsNull()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        Assert.Null(await sessions.GetAsync(session.Id, NewTenant(), Ct));
    }

    [Fact]
    public async Task Upsert_ExistingIdWithAnotherTenant_ThrowsAndLeavesTheOwnerUntouched()
    {
        var (sessions, _) = RequireStores();
        var owner = NewTenant();
        var intruder = NewTenant();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, owner, T0, "u1") { Title = "owner" }, Ct);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await sessions.UpsertAsync(new ChatSession(id, intruder, T0, "u2") { Title = "intruder" }, Ct));

        var kept = await sessions.GetAsync(id, owner, Ct);
        Assert.NotNull(kept);
        Assert.Equal("owner", kept.Title);
        Assert.Null(await sessions.GetAsync(id, intruder, Ct));
    }

    [Fact]
    public async Task Delete_RemovesTheSessionAndItsMessages()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, tenant, T0, "u1"), Ct);
        await messages.AddAsync(Message(id, tenant, "one", T0), Ct);

        await sessions.DeleteAsync(id, tenant, Ct);

        Assert.Null(await sessions.GetAsync(id, tenant, Ct));
        Assert.Empty(await messages.GetHistoryAsync(id, tenant, 50, Ct));
    }

    [Fact]
    public async Task Delete_WithAnotherTenant_DeletesNothing()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, tenant, T0, "u1"), Ct);
        await messages.AddAsync(Message(id, tenant, "one", T0), Ct);

        await sessions.DeleteAsync(id, NewTenant(), Ct);

        Assert.NotNull(await sessions.GetAsync(id, tenant, Ct));
        Assert.Single(await messages.GetHistoryAsync(id, tenant, 50, Ct));
    }

    [Fact]
    public async Task Delete_UnknownId_DoesNotThrow()
    {
        var (sessions, _) = RequireStores();

        await sessions.DeleteAsync(Guid.NewGuid(), NewTenant(), Ct);
    }

    [Fact]
    public async Task List_FiltersByTenantUserAndWindow()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var a1 = new ChatSession(Guid.NewGuid(), tenant, T0, "alice");
        var a2 = new ChatSession(Guid.NewGuid(), tenant, T0.AddDays(1), "alice");
        var b1 = new ChatSession(Guid.NewGuid(), tenant, T0.AddDays(2), "bob");
        var other = new ChatSession(Guid.NewGuid(), NewTenant(), T0.AddDays(1), "alice");
        foreach (var session in new[] { a1, a2, b1, other })
        {
            await sessions.UpsertAsync(session, Ct);
        }

        var all = await sessions.ListAsync(tenant, cancellationToken: Ct);
        var alice = await sessions.ListAsync(tenant, "alice", cancellationToken: Ct);
        var window = await sessions.ListAsync(tenant, since: T0.AddHours(12), until: T0.AddDays(1).AddHours(12), cancellationToken: Ct);

        Assert.Equal([b1.Id, a2.Id, a1.Id], all.Select(s => s.Id));
        Assert.Equal([a2.Id, a1.Id], alice.Select(s => s.Id));
        Assert.Equal([a2.Id], window.Select(s => s.Id));
    }

    [Fact]
    public async Task List_LimitAndOffset_PageWithoutOverlap()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var session = new ChatSession(Guid.NewGuid(), tenant, T0.AddMinutes(i), "u1");
            ids.Add(session.Id);
            await sessions.UpsertAsync(session, Ct);
        }

        var page1 = await sessions.ListAsync(tenant, limit: 2, offset: 0, cancellationToken: Ct);
        var page2 = await sessions.ListAsync(tenant, limit: 2, offset: 2, cancellationToken: Ct);
        var page3 = await sessions.ListAsync(tenant, limit: 2, offset: 4, cancellationToken: Ct);

        Assert.Equal(2, page1.Count);
        Assert.Equal(2, page2.Count);
        Assert.Single(page3);
        var seen = page1.Concat(page2).Concat(page3).Select(s => s.Id).ToList();
        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(Enumerable.Reverse(ids), seen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task List_LimitZeroOrNegative_ReturnsEmpty(int limit)
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        await sessions.UpsertAsync(new ChatSession(Guid.NewGuid(), tenant, T0, "u1"), Ct);

        Assert.Empty(await sessions.ListAsync(tenant, limit: limit, cancellationToken: Ct));
    }

    [Fact]
    public async Task History_ReturnsTheLatestWindowOldestFirst()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var session = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            await messages.AddAsync(Message(session, tenant, $"m{i}", T0.AddMinutes(i)), Ct);
        }

        Assert.Equal(["m2", "m3", "m4"], (await messages.GetHistoryAsync(session, tenant, 3, Ct)).Select(m => m.Content));
        Assert.Equal(5, (await messages.GetHistoryAsync(session, tenant, 50, Ct)).Count);
    }

    [Fact]
    public async Task History_LimitOne_ReturnsTheNewest()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var session = Guid.NewGuid();
        for (var i = 0; i < 3; i++)
        {
            await messages.AddAsync(Message(session, tenant, $"m{i}", T0.AddMinutes(i)), Ct);
        }

        Assert.Equal(["m2"], (await messages.GetHistoryAsync(session, tenant, 1, Ct)).Select(m => m.Content));
    }

    [Fact]
    public async Task History_UnknownSession_ReturnsEmpty()
    {
        var (_, messages) = RequireStores();

        Assert.Empty(await messages.GetHistoryAsync(Guid.NewGuid(), NewTenant(), 50, Ct));
    }

    [Fact]
    public async Task History_StaysInsideTheSession()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        await messages.AddAsync(Message(s1, tenant, "first", T0), Ct);
        await messages.AddAsync(Message(s2, tenant, "second", T0.AddMinutes(1)), Ct);

        Assert.Equal(["first"], (await messages.GetHistoryAsync(s1, tenant, 50, Ct)).Select(m => m.Content));
        Assert.Equal(["second"], (await messages.GetHistoryAsync(s2, tenant, 50, Ct)).Select(m => m.Content));
    }

    [Fact]
    public async Task History_ThreeMessagesWithOneTimestamp_ReturnInInsertionOrder()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var session = Guid.NewGuid();
        foreach (var content in new[] { "call", "result", "answer" })
        {
            await messages.AddAsync(Message(session, tenant, content, T0), Ct);
        }

        Assert.Equal(["call", "result", "answer"], (await messages.GetHistoryAsync(session, tenant, 50, Ct)).Select(m => m.Content));
        Assert.Equal(["result", "answer"], (await messages.GetHistoryAsync(session, tenant, 2, Ct)).Select(m => m.Content));
    }

    [Fact]
    public async Task Message_RoundTripsContentRunIdAndMetadata()
    {
        var (_, messages) = RequireStores();
        var tenant = NewTenant();
        var session = Guid.NewGuid();
        var run = Guid.NewGuid();
        await messages.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.Assistant, T0)
            {
                TenantId = tenant,
                Content = "hello",
                RunId = run,
                Metadata = new() { ["k"] = "v" },
            },
            Ct);

        var loaded = Assert.Single(await messages.GetHistoryAsync(session, tenant, 10, Ct));
        Assert.Equal("hello", loaded.Content);
        Assert.Equal(run, loaded.RunId);
        Assert.Equal("v", loaded.Metadata["k"]);
        Assert.Equal(ChatRole.Assistant, loaded.Role);
    }

    [Theory]
    [InlineData("gemini-3.8-flash")]
    [InlineData("us.anthropic.claude-haiku-4-5-20251001-v1:0")]
    [InlineData("vendor/model$1.5..%2E")]
    public async Task IncrementUsage_WithAModelIdHoldingDotsOrDollars_KeepsOneReadableEntryPerModel(string modelId)
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        var key = $"prov.ider|{modelId}";

        await sessions.IncrementUsageAsync(session.Id, tenant, "prov.ider", modelId, new TokenUsage(3, 4, 7, 0), 0.5m, "USD", Ct);
        var updated = await sessions.IncrementUsageAsync(session.Id, tenant, "prov.ider", modelId, new TokenUsage(1, 2, 3, 0), 0.25m, "USD", Ct);
        await sessions.IncrementUnpricedCallsAsync(session.Id, tenant, "prov.ider", modelId, 2, Ct);

        Assert.Equal(key, Assert.Single(updated!.ModelUsage).Key);
        var loaded = (await sessions.GetAsync(session.Id, tenant, Ct))!;
        AssertEntry(loaded);

        // Writing the whole session back and counting again stays in the same entry.
        await sessions.UpsertAsync(loaded, Ct);
        await sessions.IncrementUsageAsync(session.Id, tenant, "prov.ider", modelId, new TokenUsage(0, 0, 0, 0), 0m, "USD", Ct);
        AssertEntry((await sessions.GetAsync(session.Id, tenant, Ct))!);

        void AssertEntry(ChatSession current)
        {
            var (name, usage) = Assert.Single(current.ModelUsage);
            Assert.Equal(key, name);
            Assert.Equal("prov.ider", usage.Provider);
            Assert.Equal(modelId, usage.ModelId);
            Assert.Equal(4, usage.Tokens.InputTokens);
            Assert.Equal(6, usage.Tokens.OutputTokens);
            Assert.Equal(0.75m, usage.Cost);
            Assert.Equal(2, usage.UnpricedCalls);
        }
    }

    [Fact]
    public async Task IncrementUsage_UnknownSession_ReturnsNull()
    {
        var (sessions, _) = RequireStores();

        var result = await sessions.IncrementUsageAsync(
            Guid.NewGuid(), NewTenant(), "provider", "model", new TokenUsage(1, 1, 2, 0), 0.01m, "USD", Ct);

        Assert.Null(result);
    }

    [Fact]
    public async Task Rename_ChangesOnlyTheTitle_AndKeepsTheUsageTotals()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1") { Title = "Before", Metadata = new() { ["k"] = "v" } };
        await sessions.UpsertAsync(session, Ct);
        await sessions.IncrementUsageAsync(session.Id, tenant, "provider", "model", new TokenUsage(3, 4, 7, 0), 0.5m, "USD", Ct);

        var renamed = await sessions.RenameAsync(session.Id, tenant, "After", Ct);

        Assert.NotNull(renamed);
        Assert.Equal("After", renamed.Title);
        var loaded = await sessions.GetAsync(session.Id, tenant, Ct);
        Assert.NotNull(loaded);
        Assert.Equal("After", loaded.Title);
        Assert.Equal("u1", loaded.UserId);
        Assert.Equal("v", loaded.Metadata["k"]);
        Assert.Equal(T0, loaded.CreatedAt);
        Assert.Equal(0.5m, loaded.TotalCost);
        Assert.Equal(3, loaded.TotalUsage.InputTokens);
        Assert.Contains("provider|model", loaded.ModelUsage.Keys);
    }

    [Fact]
    public async Task Rename_UnknownSessionOrAnotherTenant_ReturnsNullAndChangesNothing()
    {
        var (sessions, _) = RequireStores();
        var owner = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), owner, T0, "u1") { Title = "Mine" };
        await sessions.UpsertAsync(session, Ct);

        Assert.Null(await sessions.RenameAsync(Guid.NewGuid(), owner, "Nope", Ct));
        Assert.Null(await sessions.RenameAsync(session.Id, NewTenant(), "Hijacked", Ct));

        Assert.Equal("Mine", (await sessions.GetAsync(session.Id, owner, Ct))!.Title);
    }

    private static SessionSkillActivation Activation(AgentId agent, string key, int version = 1)
        => new(agent, key, version, string.Empty, T0);

    [Fact]
    public async Task ActivateSkill_KeepsTheOrderOfFirstActivation_AndIsIdempotent()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var agent = new AgentId(Guid.NewGuid());
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        Assert.Equal(SkillActivationOutcome.Activated, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "b.skill"), 8, Ct));
        Assert.Equal(SkillActivationOutcome.Activated, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "a.skill", 3), 8, Ct));
        Assert.Equal(SkillActivationOutcome.AlreadyActive, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "B.Skill"), 8, Ct));

        var loaded = (await sessions.GetAsync(session.Id, tenant, Ct))!;
        Assert.Equal(["b.skill", "a.skill"], loaded.ActiveSkills.Select(entry => entry.SkillKey));
        Assert.Equal([1, 3], loaded.ActiveSkills.Select(entry => entry.Version));
        Assert.All(loaded.ActiveSkills, entry => Assert.Equal(agent, entry.AgentId));
    }

    [Fact]
    public async Task ActivateSkill_RefusesAboveTheLimit_ButStillAnswersAlreadyActive()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var agent = new AgentId(Guid.NewGuid());
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        Assert.Equal(SkillActivationOutcome.Activated, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "one"), 2, Ct));
        Assert.Equal(SkillActivationOutcome.Activated, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "two"), 2, Ct));
        Assert.Equal(SkillActivationOutcome.LimitReached, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "three"), 2, Ct));
        Assert.Equal(SkillActivationOutcome.AlreadyActive, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "two"), 2, Ct));

        Assert.Equal(["one", "two"], (await sessions.GetAsync(session.Id, tenant, Ct))!.ActiveSkills.Select(entry => entry.SkillKey));
    }

    [Fact]
    public async Task ActivateSkill_ForAnotherTenantOrUnknownSession_ChangesNothing()
    {
        var (sessions, _) = RequireStores();
        var owner = NewTenant();
        var agent = new AgentId(Guid.NewGuid());
        var session = new ChatSession(Guid.NewGuid(), owner, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        Assert.Equal(SkillActivationOutcome.SessionNotFound, await sessions.ActivateSkillAsync(session.Id, NewTenant(), Activation(agent, "one"), 8, Ct));
        Assert.Equal(SkillActivationOutcome.SessionNotFound, await sessions.ActivateSkillAsync(Guid.NewGuid(), owner, Activation(agent, "one"), 8, Ct));

        Assert.Empty((await sessions.GetAsync(session.Id, owner, Ct))!.ActiveSkills);
    }

    [Fact]
    public async Task ActivateSkill_DoesNotLoseAConcurrentUsageIncrement()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var agent = new AgentId(Guid.NewGuid());
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        await Task.WhenAll(
            sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "one"), 8, Ct).AsTask(),
            sessions.IncrementUsageAsync(session.Id, tenant, "p", "m", new TokenUsage(10, 5, 15), 0.5m, "USD", Ct).AsTask(),
            sessions.ActivateSkillAsync(session.Id, tenant, Activation(agent, "two"), 8, Ct).AsTask());

        var loaded = (await sessions.GetAsync(session.Id, tenant, Ct))!;
        Assert.Equal(2, loaded.ActiveSkills.Count);
        Assert.Equal(10, loaded.TotalUsage.InputTokens);
    }

    [Fact]
    public async Task RemoveActiveSkills_RemovesOnlyTheAgentsNamedKeys_AndKeepsTheOrder()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var agent = new AgentId(Guid.NewGuid());
        var other = new AgentId(Guid.NewGuid());
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        foreach (var (who, key) in new[] { (agent, "one"), (other, "one"), (agent, "two"), (agent, "three") })
        {
            await sessions.ActivateSkillAsync(session.Id, tenant, Activation(who, key), 8, Ct);
        }

        await sessions.RemoveActiveSkillsAsync(session.Id, tenant, agent, ["ONE", "three", "missing"], Ct);
        await sessions.RemoveActiveSkillsAsync(session.Id, NewTenant(), agent, ["two"], Ct);

        var loaded = (await sessions.GetAsync(session.Id, tenant, Ct))!;
        Assert.Equal([(other.Value, "one"), (agent.Value, "two")], loaded.ActiveSkills.Select(entry => (entry.AgentId.Value, entry.SkillKey)));
    }

    [Fact]
    public async Task ASessionStoredWithoutActiveSkills_ReadsAsAnEmptyList()
    {
        var (sessions, _) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);

        var loaded = (await sessions.GetAsync(session.Id, tenant, Ct))!;
        Assert.Empty(loaded.ActiveSkills);
        Assert.Equal(SkillActivationOutcome.Activated, await sessions.ActivateSkillAsync(session.Id, tenant, Activation(new AgentId(Guid.NewGuid()), "late"), 1, Ct));
    }

    [Fact]
    public async Task AddIfAbsent_SameIdTwice_StoresOnceAndReturnsTheStoredRecord()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        var message = Message(session.Id, tenant, "first", T0);

        var first = await messages.AddIfAbsentAsync(message, Ct);
        var second = await messages.AddIfAbsentAsync(message with { Content = "second attempt" }, Ct);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(message.Id, second.Message.Id);
        Assert.Equal("first", second.Message.Content);
        Assert.True(first.Message.Sequence > 0);
        Assert.Equal(first.Message.Sequence, second.Message.Sequence);
        Assert.Single(await messages.GetHistoryAsync(session.Id, tenant, 50, Ct));
    }

    [Fact]
    public async Task AddIfAbsent_ConcurrentCallsWithOneId_StoreOnce()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        var message = Message(session.Id, tenant, "once", T0);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => messages.AddIfAbsentAsync(message, Ct).AsTask()));

        Assert.Equal(1, results.Count(result => result.Created));
        Assert.Single(await messages.GetHistoryAsync(session.Id, tenant, 50, Ct));
    }

    [Fact]
    public async Task GetAfter_ReturnsOnlyLaterMessagesOldestFirst_ForTheTenantOnly()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        for (var index = 1; index <= 5; index++)
        {
            await messages.AddAsync(Message(session.Id, tenant, $"m{index}", T0.AddSeconds(index)), Ct);
        }

        var all = await messages.GetAfterAsync(session.Id, tenant, 0, 50, Ct);
        Assert.Equal(["m1", "m2", "m3", "m4", "m5"], all.Select(message => message.Content));
        Assert.True(all.Zip(all.Skip(1)).All(pair => pair.First.Sequence < pair.Second.Sequence));

        var later = await messages.GetAfterAsync(session.Id, tenant, all[2].Sequence, 50, Ct);
        Assert.Equal(["m4", "m5"], later.Select(message => message.Content));

        Assert.Equal(["m1", "m2"], (await messages.GetAfterAsync(session.Id, tenant, 0, 2, Ct)).Select(message => message.Content));
        Assert.Empty(await messages.GetAfterAsync(session.Id, tenant, all[4].Sequence, 50, Ct));
        Assert.Empty(await messages.GetAfterAsync(session.Id, NewTenant(), 0, 50, Ct));
        Assert.Empty(await messages.GetAfterAsync(session.Id, tenant, 0, 0, Ct));
    }

    [Fact]
    public async Task GetAfterMessage_ReturnsTheMessagesAfterTheAnchorOldestFirst_AndNullWhenTheAnchorIsNotThere()
    {
        var (sessions, messages) = RequireStores();
        var tenant = NewTenant();
        var session = new ChatSession(Guid.NewGuid(), tenant, T0, "u1");
        await sessions.UpsertAsync(session, Ct);
        var stored = new List<ChatMessageRecord>();
        for (var index = 1; index <= 5; index++)
        {
            var message = Message(session.Id, tenant, $"m{index}", T0.AddSeconds(index));
            await messages.AddAsync(message, Ct);
            stored.Add(message);
        }

        var later = await messages.GetAfterMessageAsync(session.Id, tenant, stored[1].Id, 50, Ct);
        Assert.NotNull(later);
        Assert.Equal(["m3", "m4", "m5"], later.Select(message => message.Content));
        Assert.True(later.Zip(later.Skip(1)).All(pair => pair.First.Sequence < pair.Second.Sequence));

        Assert.Equal(["m3", "m4"], (await messages.GetAfterMessageAsync(session.Id, tenant, stored[1].Id, 2, Ct))!.Select(message => message.Content));
        Assert.Empty((await messages.GetAfterMessageAsync(session.Id, tenant, stored[4].Id, 50, Ct))!);
        Assert.Empty((await messages.GetAfterMessageAsync(session.Id, tenant, stored[0].Id, 0, Ct))!);

        // The anchor is not in the session for this tenant, or not in the session at all: null, not an empty answer.
        Assert.Null(await messages.GetAfterMessageAsync(session.Id, NewTenant(), stored[1].Id, 50, Ct));
        Assert.Null(await messages.GetAfterMessageAsync(session.Id, tenant, Guid.NewGuid(), 50, Ct));
        Assert.Null(await messages.GetAfterMessageAsync(Guid.NewGuid(), tenant, stored[1].Id, 50, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    private static ChatMessageRecord Message(Guid sessionId, string tenant, string content, DateTimeOffset at)
        => new(Guid.NewGuid(), sessionId, ChatRole.User, at) { TenantId = tenant, Content = content };

    private (IChatSessionStore Sessions, IChatMessageStore Messages) RequireStores()
    {
        if (_stores is null)
        {
            Assert.Skip("The chat stores are not available in this environment.");
        }

        return _stores.Value;
    }
}
