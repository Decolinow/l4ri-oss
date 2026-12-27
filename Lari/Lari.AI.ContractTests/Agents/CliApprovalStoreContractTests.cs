using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Agents;

/// <summary>
/// Behavioral contract every <see cref="ICliApprovalStore"/> adapter must satisfy. The suite owns the clock so expiry is
/// deterministic; an adapter returns null from <see cref="CreateStoreAsync"/> when its backing service is unavailable.
/// </summary>
public abstract class CliApprovalStoreContractTests : IAsyncLifetime
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private ICliApprovalStore? _store;
    protected ContractClock Clock { get; } = new();

    protected abstract Task<ICliApprovalStore?> CreateStoreAsync(TimeProvider clock);
    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync(Clock);
    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private ICliApprovalStore Store => _store ?? throw new Xunit.Sdk.XunitException("store unavailable");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ValueTask<CliApprovalRecord> Request(string tenant = "t", string user = "u", string session = "s", string op = "write_file", string hash = "h") =>
        Store.RequestAsync(tenant, user, session, op, hash, "summary", Ttl, Ct);

    private ValueTask<bool> Consume(string tenant = "t", string user = "u", string session = "s", string op = "write_file", string hash = "h") =>
        Store.TryConsumeAsync(tenant, user, session, op, hash, Ct);

    [Fact]
    public async Task Request_CreatesPendingRecord_AndRepeatedRequestReturnsTheSameOne()
    {
        if (_store is null) return;
        var first = await Request();
        var second = await Request();

        Assert.Equal(CliApprovalState.Pending, first.State);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("summary", first.Summary);
        Assert.Equal(Clock.GetUtcNow().ToUnixTimeSeconds() + (long)Ttl.TotalSeconds, first.ExpiresAt.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Request_StoresTheRunThatAsked_AndItSurvivesDecisionAndList()
    {
        if (_store is null) return;
        var runId = Guid.NewGuid();
        var created = await Store.RequestAsync("t", "u", "s", "write_file", "h-run", "summary", Ttl, Ct, runId);
        var repeated = await Store.RequestAsync("t", "u", "s", "write_file", "h-run", "summary", Ttl, Ct, Guid.NewGuid());
        var decided = await Store.DecideAsync(created.Id, "t", true, "admin", Ct);

        Assert.Equal(runId, created.RunId);
        // The live record keeps the run that created it.
        Assert.Equal(runId, repeated.RunId);
        Assert.Equal(runId, decided!.RunId);
        Assert.Equal(runId, Assert.Single(await Store.ListAsync("t", null, Ct)).RunId);
        Assert.Null((await Request(hash: "no-run")).RunId);
    }

    [Fact]
    public async Task Get_ReturnsTheRecordOfTheTenant_WithExpiryApplied()
    {
        if (_store is null) return;
        var record = await Request();

        Assert.Equal(record.Id, (await Store.GetAsync(record.Id, "t", Ct))!.Id);
        Assert.Null(await Store.GetAsync(record.Id, "other", Ct));
        Assert.Null(await Store.GetAsync(Guid.NewGuid(), "t", Ct));

        Clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        Assert.Equal(CliApprovalState.Expired, (await Store.GetAsync(record.Id, "t", Ct))!.State);
    }

    [Fact]
    public async Task ConcurrentRequests_NeverCreateTwoLiveRecords()
    {
        if (_store is null) return;
        var records = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () => await Request())));

        Assert.Single(records.Select(r => r.Id).Distinct());
        Assert.Single(await Store.ListAsync("t", null, Ct));
    }

    [Fact]
    public async Task Consume_RequiresApproval_AndHappensExactlyOnce()
    {
        if (_store is null) return;
        var record = await Request();
        Assert.False(await Consume());

        var approved = await Store.DecideAsync(record.Id, "t", true, "admin", Ct);
        Assert.Equal(CliApprovalState.Approved, approved!.State);
        Assert.Equal("admin", approved.DecidedBy);

        Assert.True(await Consume());
        Assert.False(await Consume());
        Assert.Equal(CliApprovalState.Consumed, (await Store.ListAsync("t", null, Ct)).Single().State);
    }

    [Fact]
    public async Task ConcurrentConsumes_OfOneApproval_HaveExactlyOneWinner()
    {
        if (_store is null) return;
        var record = await Request();
        await Store.DecideAsync(record.Id, "t", true, "admin", Ct);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () => await Consume())));

        Assert.Equal(1, results.Count(won => won));
    }

    [Fact]
    public async Task Rejected_NeverConsumes_AndAFreshRequestStartsOver()
    {
        if (_store is null) return;
        var record = await Request();
        Assert.Equal(CliApprovalState.Rejected, (await Store.DecideAsync(record.Id, "t", false, "admin", Ct))!.State);

        Assert.False(await Consume());
        Assert.Null(await Store.DecideAsync(record.Id, "t", true, "admin", Ct));
        Assert.NotEqual(record.Id, (await Request()).Id);
    }

    [Fact]
    public async Task Revoke_BlocksAnApprovedRecordFromBeingConsumed()
    {
        if (_store is null) return;
        var record = await Request();
        await Store.DecideAsync(record.Id, "t", true, "admin", Ct);

        var revoked = await Store.RevokeAsync(record.Id, "t", "admin", Ct);

        Assert.Equal(CliApprovalState.Revoked, revoked!.State);
        Assert.False(await Consume());
        Assert.Null(await Store.RevokeAsync(record.Id, "t", "admin", Ct));
    }

    [Fact]
    public async Task Expiry_StopsPendingAndApprovedRecords_AndAllowsANewRequest()
    {
        if (_store is null) return;
        var pending = await Request(hash: "p");
        var approved = await Request(hash: "a");
        await Store.DecideAsync(approved.Id, "t", true, "admin", Ct);

        Clock.Advance(Ttl + TimeSpan.FromSeconds(1));

        Assert.False(await Consume(hash: "a"));
        Assert.Null(await Store.DecideAsync(pending.Id, "t", true, "admin", Ct));
        Assert.All(await Store.ListAsync("t", null, Ct), r => Assert.Equal(CliApprovalState.Expired, r.State));
        Assert.NotEqual(pending.Id, (await Request(hash: "p")).Id);
    }

    [Fact]
    public async Task Records_AreIsolatedByTenantUserSessionOperationAndArguments()
    {
        if (_store is null) return;
        var record = await Request();
        Assert.Null(await Store.DecideAsync(record.Id, "other-tenant", true, "admin", Ct));
        Assert.Null(await Store.RevokeAsync(record.Id, "other-tenant", "admin", Ct));
        await Store.DecideAsync(record.Id, "t", true, "admin", Ct);

        Assert.False(await Consume(tenant: "other"));
        Assert.False(await Consume(user: "other"));
        Assert.False(await Consume(session: "other"));
        Assert.False(await Consume(op: "run_command"));
        Assert.False(await Consume(hash: "other"));
        Assert.True(await Consume());
    }

    [Fact]
    public async Task List_IsNewestFirstAndFiltersByTenantAndUser()
    {
        if (_store is null) return;
        var first = await Request(hash: "1");
        Clock.Advance(TimeSpan.FromSeconds(5));
        var second = await Request(hash: "2");
        Clock.Advance(TimeSpan.FromSeconds(5));
        await Request(user: "someone-else", hash: "3");
        await Request(tenant: "other-tenant", hash: "4");

        var all = await Store.ListAsync("t", null, Ct);
        Assert.Equal(3, all.Count);
        Assert.Equal(first.Id, all[^1].Id);
        Assert.Equal(second.Id, all.Single(r => r.UserId == "u" && r.ArgumentsHash == "2").Id);
        Assert.Equal(2, (await Store.ListAsync("t", "u", Ct)).Count);
    }
}
