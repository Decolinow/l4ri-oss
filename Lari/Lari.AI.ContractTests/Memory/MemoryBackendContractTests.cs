using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Memory;

/// <summary>
/// Behavioral contract every <see cref="IMemoryBackend"/> must satisfy: tenant and user isolation, session filter,
/// score range and ordering, limit clamping, replace-by-id and owner-scoped deletion. Test words are neither stop
/// words nor stemmable, so stemming full-text engines and plain term matching agree.
/// </summary>
public abstract class MemoryBackendContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private IMemoryBackend? _backend;

    protected abstract Task<IMemoryBackend?> CreateBackendAsync();

    protected virtual ValueTask DisposeBackendAsync() => ValueTask.CompletedTask;

    /// <summary>Whether the backend looks up a memory by its content; the full-text tiers do.</summary>
    protected virtual bool SupportsContentLookup => false;

    /// <summary>Whether the backend keeps one memory per content of a user; the database full-text tiers do.</summary>
    protected virtual bool RefusesDuplicateContent => false;

    [Fact]
    public async Task ParallelSavesOfTheSameContent_StoreOneMemory()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(RefusesDuplicateContent, "The backend does not keep contents unique.");
        var (tenant, user) = NewOwner();
        // The first write creates the schema.
        await backend.SaveAsync(Memory(Id("first"), "zephyr basalt", tenant, user), Ct);

        var refused = 0;
        await Task.WhenAll(Enumerable.Range(0, 32).Select(index => Task.Run(async () =>
        {
            try
            {
                await backend.SaveAsync(Memory(Id($"m{index}"), index % 2 == 0 ? "Zephyr quartz" : " zephyr  QUARTZ ", tenant, user), Ct);
            }
            catch (DuplicateMemoryException)
            {
                Interlocked.Increment(ref refused);
            }
        }, Ct)));

        Assert.Equal(31, refused);
        Assert.Equal(2, (await backend.SearchAsync(tenant, user, "zephyr", null, 50, Ct)).Count);
    }

    [Fact]
    public async Task EditingAMemoryIntoTheContentOfAnother_IsStored()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(RefusesDuplicateContent, "The backend does not keep contents unique.");
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m2"), "zephyr basalt", tenant, user), Ct);

        await backend.SaveAsync(Memory(Id("m2"), "zephyr quartz", tenant, user), Ct);

        Assert.All(await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct), hit => Assert.Equal("zephyr quartz", hit.Content));
    }

    [Fact]
    public async Task FindByContent_MatchesTheWholeContentOfTheOwnerOnly()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(SupportsContentLookup, "The backend does not look up by content.");
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "Zephyr  quartz (v1.0)\nnotes", tenant, user), Ct);

        Assert.Equal(Id("m1"), (await backend.FindByContentAsync(tenant, user, " zephyr QUARTZ (v1.0) notes ", Ct))?.Id);
        Assert.Null(await backend.FindByContentAsync(tenant, user, "zephyr quartz", Ct));
        Assert.Null(await backend.FindByContentAsync(tenant, user, "zephyr quartz (v1x0) notes", Ct));
        Assert.Null(await backend.FindByContentAsync(tenant, $"other-{user}", "zephyr quartz (v1.0) notes", Ct));
    }

    public async ValueTask InitializeAsync() => _backend = await CreateBackendAsync();

    public ValueTask DisposeAsync() => DisposeBackendAsync();

    [Fact]
    public async Task Save_ThenSearch_FindsTheMemory()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        var results = await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct);

        var hit = Assert.Single(results);
        Assert.Equal(Id("m1"), hit.Id);
        Assert.Equal("zephyr quartz", hit.Content);
    }

    [Fact]
    public async Task Search_NeverCrossesTenant()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.Empty(await backend.SearchAsync($"other-{tenant}", user, "zephyr", null, 5, Ct));
    }

    [Fact]
    public async Task Search_NeverCrossesUser()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.Empty(await backend.SearchAsync(tenant, $"other-{user}", "zephyr", null, 5, Ct));
    }

    [Fact]
    public async Task Search_WithSession_ReturnsOnlyThatSession()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr one", tenant, user, session: "s1"), Ct);
        await backend.SaveAsync(Memory(Id("m2"), "zephyr two", tenant, user, session: "s2"), Ct);

        var inSession = await backend.SearchAsync(tenant, user, "zephyr", "s1", 5, Ct);
        var everywhere = await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct);

        Assert.Equal([Id("m1")], inSession.Select(r => r.Id));
        Assert.Equal([Id("m1"), Id("m2")], everywhere.Select(r => r.Id).Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Search_BlankQuery_ReturnsEmptyAndDoesNotThrow(string query)
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.Empty(await backend.SearchAsync(tenant, user, query, null, 5, Ct));
    }

    [Theory]
    [InlineData("a' OR 1=1 --")]
    [InlineData("(unbalanced")]
    [InlineData("x:y AND")]
    public async Task Search_HostileQuery_DoesNotThrow(string query)
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        var results = await backend.SearchAsync(tenant, user, query, null, 5, Ct);

        Assert.NotNull(results);
    }

    [Fact]
    public async Task Search_ScoresAreBetweenZeroAndOne()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz marmot", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m2"), "zephyr", tenant, user), Ct);

        var results = await backend.SearchAsync(tenant, user, "zephyr quartz marmot", null, 10, Ct);

        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.InRange(r.Score, 0.0, 1.0));
    }

    [Fact]
    public async Task Search_ResultsAreOrderedByScoreDescending()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m2"), "zephyr quartz", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m3"), "zephyr quartz marmot", tenant, user), Ct);

        var results = await backend.SearchAsync(tenant, user, "zephyr quartz marmot", null, 10, Ct);

        Assert.True(results.Count >= 2);
        Assert.Equal(results.OrderByDescending(r => r.Score).Select(r => r.Id), results.Select(r => r.Id));
    }

    [Fact]
    public async Task Search_LimitOne_ReturnsOne()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr one", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m2"), "zephyr two", tenant, user), Ct);

        Assert.Single(await backend.SearchAsync(tenant, user, "zephyr", null, 1, Ct));
    }

    [Fact]
    public async Task Search_LimitAboveFifty_ReturnsAtMostFifty()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        for (var i = 0; i < 55; i++)
        {
            await backend.SaveAsync(Memory(Id($"m{i}"), $"zephyr entry{i}", tenant, user), Ct);
        }

        var results = await backend.SearchAsync(tenant, user, "zephyr", null, 80, Ct);

        Assert.Equal(MemoryRetrievalLimits.MaxTopKPerBackend, results.Count);
    }

    [Fact]
    public async Task Search_MoreTermsMatched_ScoresHigher()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("few"), "zephyr lantern", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("many"), "zephyr quartz marmot", tenant, user), Ct);

        var results = await backend.SearchAsync(tenant, user, "zephyr quartz marmot", null, 10, Ct);

        var many = Assert.Single(results, r => r.Id == Id("many"));
        var few = Assert.Single(results, r => r.Id == Id("few"));
        Assert.True(many.Score > few.Score, $"many={many.Score} few={few.Score}");
    }

    [Fact]
    public async Task Save_SameIdTwice_ReplacesTheContent()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr first", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("m1"), "quartz second", tenant, user), Ct);

        var hit = Assert.Single(await backend.SearchAsync(tenant, user, "quartz", null, 5, Ct));
        Assert.Equal(Id("m1"), hit.Id);
        Assert.Equal("quartz second", hit.Content);
        Assert.DoesNotContain(
            await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct),
            r => r.Content == "zephyr first");
    }

    [Fact]
    public async Task Save_ExistingIdFromAnotherTenant_DoesNotMoveOrExposeTheMemory()
    {
        var backend = RequireBackend();
        var (owner, user) = NewOwner();
        var intruder = $"intruder-{owner}";
        await backend.SaveAsync(Memory(Id("shared-id"), "zephyr owner", owner, user), Ct);

        try
        {
            await backend.SaveAsync(Memory(Id("shared-id"), "quartz intruder", intruder, user), Ct);
        }
        catch (UnauthorizedAccessException)
        {
            // Refusing the write is as good as ignoring it.
        }

        var kept = Assert.Single(await backend.SearchAsync(owner, user, "zephyr quartz", null, 5, Ct));
        Assert.Equal("zephyr owner", kept.Content);
        Assert.DoesNotContain(
            await backend.SearchAsync(intruder, user, "zephyr quartz", null, 5, Ct),
            r => r.Content == "zephyr owner");
    }

    [Fact]
    public async Task Exists_FollowsSaveAndDelete_AndIsScopedToTheOwner()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();

        Assert.False(await backend.ExistsAsync(tenant, user, Id("m1"), Ct));
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.True(await backend.ExistsAsync(tenant, user, Id("m1"), Ct));
        Assert.False(await backend.ExistsAsync(tenant, $"other-{user}", Id("m1"), Ct));
        Assert.False(await backend.ExistsAsync($"other-{tenant}", user, Id("m1"), Ct));
        await backend.DeleteAsync(tenant, user, Id("m1"), Ct);
        Assert.False(await backend.ExistsAsync(tenant, user, Id("m1"), Ct));
    }

    [Fact]
    public async Task Delete_ByOwner_ReturnsTrueThenFalse()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.True(await backend.DeleteAsync(tenant, user, Id("m1"), Ct));
        Assert.False(await backend.DeleteAsync(tenant, user, Id("m1"), Ct));
        Assert.DoesNotContain(await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct), r => r.Id == Id("m1"));
    }

    [Fact]
    public async Task Delete_ByAnotherUserOrTenant_ReturnsFalseAndKeepsIt()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("m1"), "zephyr quartz", tenant, user), Ct);

        Assert.False(await backend.DeleteAsync(tenant, $"other-{user}", Id("m1"), Ct));
        Assert.False(await backend.DeleteAsync($"other-{tenant}", user, Id("m1"), Ct));
        Assert.Contains(await backend.SearchAsync(tenant, user, "zephyr", null, 5, Ct), r => r.Id == Id("m1"));
    }

    [Fact]
    public async Task Delete_UnknownId_ReturnsFalse()
    {
        var backend = RequireBackend();
        var (tenant, user) = NewOwner();

        Assert.False(await backend.DeleteAsync(tenant, user, Id("does-not-exist"), Ct));
    }

    [Fact]
    public void BackendName_IsNotEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(RequireBackend().BackendName));
    }

    [Fact]
    public async Task APrivateMemory_IsReturnedToItsAgentOnly()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(backend.SupportsAgentScope, "The backend does not keep memories private to an agent.");
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("shared"), "zephyr basalt", tenant, user), Ct);
        await backend.SaveAsync(Memory(Id("mine"), "zephyr quartz", tenant, user) with { AgentScope = "agent-a" }, Ct);
        await backend.SaveAsync(Memory(Id("theirs"), "zephyr obsidian", tenant, user) with { AgentScope = "agent-b" }, Ct);

        var own = await backend.SearchVisibleAsync(tenant, user, "zephyr", null, 10, "agent-a", Ct);
        Assert.Equal([Id("mine"), Id("shared")], own.Select(hit => hit.Id).Order(StringComparer.Ordinal));
        Assert.Equal("agent-a", own.Single(hit => hit.Id == Id("mine")).AgentScope);
        Assert.Null(own.Single(hit => hit.Id == Id("shared")).AgentScope);
        // Also within one session.
        Assert.DoesNotContain(
            await backend.SearchVisibleAsync(tenant, user, "zephyr", "s1", 10, "agent-a", Ct), hit => hit.Id == Id("theirs"));
        // Who names no agent, or an unknown one, sees the shared memory only.
        Assert.Equal([Id("shared")], (await backend.SearchAsync(tenant, user, "zephyr", null, 10, Ct)).Select(hit => hit.Id));
        Assert.Equal([Id("shared")], (await backend.SearchVisibleAsync(tenant, user, "zephyr", null, 10, null, Ct)).Select(hit => hit.Id));
        Assert.Equal([Id("shared")], (await backend.SearchVisibleAsync(tenant, user, "zephyr", null, 10, "agent-c", Ct)).Select(hit => hit.Id));
    }

    [Fact]
    public async Task APrivateMemory_IsFoundByContentForItsAgentOnly_AndEachAgentMayKeepTheSameFact()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(backend.SupportsAgentScope && SupportsContentLookup, "The backend does not look up private memories by content.");
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("a"), "zephyr quartz", tenant, user) with { AgentScope = "agent-a" }, Ct);
        await backend.SaveAsync(Memory(Id("b"), "zephyr quartz", tenant, user) with { AgentScope = "agent-b" }, Ct);

        Assert.Equal(Id("a"), (await backend.FindVisibleByContentAsync(tenant, user, "zephyr quartz", "agent-a", Ct))?.Id);
        Assert.Null(await backend.FindByContentAsync(tenant, user, "zephyr quartz", Ct));
        Assert.Null(await backend.FindVisibleByContentAsync(tenant, user, "zephyr quartz", "agent-c", Ct));
    }

    [Fact]
    public async Task ErasingAUser_RemovesThePrivateMemoriesToo()
    {
        var backend = RequireBackend();
        Assert.SkipUnless(backend.SupportsAgentScope, "The backend does not keep memories private to an agent.");
        var (tenant, user) = NewOwner();
        await backend.SaveAsync(Memory(Id("one"), "zephyr quartz", tenant, user) with { AgentScope = "agent-a" }, Ct);
        await backend.SaveAsync(Memory(Id("two"), "zephyr basalt", tenant, user) with { AgentScope = "agent-a" }, Ct);

        Assert.True(await backend.DeleteAsync(tenant, user, Id("one"), Ct));
        await backend.DeleteAllForUserAsync(tenant, user, Ct);

        // A backend that cannot erase by owner keeps the second one for the per-memory delete.
        await backend.DeleteAsync(tenant, user, Id("two"), Ct);
        Assert.Empty(await backend.SearchVisibleAsync(tenant, user, "zephyr", null, 10, "agent-a", Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Contained in every tenant and user id this test instance creates, so a store can clean up after it.</summary>
    protected string RunMarker { get; } = $"c{Guid.NewGuid():N}";

    /// <summary>Memory ids are made unique per test instance, because durable stores share one table or collection.</summary>
    private string Id(string name) => $"{RunMarker}-{name}";

    private (string Tenant, string User) NewOwner()
    {
        var suffix = $"{RunMarker}-{Guid.NewGuid():N}";
        return ($"tenant-{suffix}", $"user-{suffix}");
    }

    private static UserMemory Memory(string id, string content, string tenant, string user, string session = "s1")
        => new(id, content, tenant, user, session, "run", "fact", 3, "why", T0);

    private IMemoryBackend RequireBackend()
    {
        if (_backend is null)
        {
            Assert.Skip("The memory backend is not available in this environment.");
        }

        return _backend;
    }
}
