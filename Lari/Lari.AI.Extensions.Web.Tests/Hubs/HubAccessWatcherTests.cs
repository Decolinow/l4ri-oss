using System.Security.Claims;
using Lari.AI.Api.Hubs;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Hubs;

public sealed class HubAccessWatcherTests
{
    private sealed class Context(string connectionId, string tenant, string user) : HubCallerContext
    {
        public bool Aborted { get; private set; }

        public override string ConnectionId => connectionId;

        public override string? UserIdentifier => user;

        public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user), new Claim(LariClaimTypes.TenantId, tenant)], "test"));

        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();

        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort() => Aborted = true;
    }

    private sealed class Resolver(HashSet<string> withAccess) : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(
                withAccess.Contains(tenantId + "/" + userId)
                    ? new EffectiveAccess(userId, tenantId, "e", "n", "u", [], [], [], [])
                    : null);
    }

    private sealed class Notifier : IAccessChangeNotifier
    {
        public event Action<string?>? TenantAccessChanged;

        public void Raise(string? tenant) => TenantAccessChanged?.Invoke(tenant);
    }

    [Fact]
    public async Task ConnectionsOfAUserWhoLostAccessAreClosedAndOthersStayOpen()
    {
        var watcher = new HubAccessWatcher(new Resolver(["t1/active"]));
        var gone = new Context("c1", "t1", "gone");
        var active = new Context("c2", "t1", "active");
        var otherTenant = new Context("c3", "t2", "gone");
        watcher.Register(gone);
        watcher.Register(active);
        watcher.Register(otherTenant);

        var closed = await watcher.RecheckAsync("t1");

        Assert.Equal(1, closed);
        Assert.True(gone.Aborted);
        Assert.False(active.Aborted);
        Assert.False(otherTenant.Aborted); // another tenant: not re-checked by a change of t1
    }

    [Fact]
    public async Task ANullTenantRechecksEveryConnectionAndADisconnectedOneIsForgotten()
    {
        var watcher = new HubAccessWatcher(new Resolver([]));
        var a = new Context("c1", "t1", "x");
        var b = new Context("c2", "t2", "y");
        watcher.Register(a);
        watcher.Register(b);
        watcher.Unregister("c2");

        Assert.Equal(1, await watcher.RecheckAsync(null));
        Assert.True(a.Aborted);
        Assert.False(b.Aborted);
        Assert.Equal(1, watcher.Connections);
    }

    [Fact]
    public async Task AnAccessChangeAnnouncedByTheCacheTriggersTheRecheck()
    {
        var notifier = new Notifier();
        using var watcher = new HubAccessWatcher(new Resolver([]), notifier);
        var context = new Context("c1", "t1", "gone");
        watcher.Register(context);

        notifier.Raise("t1");

        var until = DateTime.UtcNow.AddSeconds(5);
        while (!context.Aborted && DateTime.UtcNow < until)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(context.Aborted);
    }

    [Fact]
    public async Task AResolverFailureLeavesTheConnectionOpen()
    {
        var watcher = new HubAccessWatcher(new ThrowingResolver());
        var context = new Context("c1", "t1", "x");
        watcher.Register(context);

        Assert.Equal(0, await watcher.RecheckAsync("t1"));
        Assert.False(context.Aborted);
    }

    // ---- run subscriptions are re-authorized (security review M3) ----

    private sealed class MutableResolver : IEffectiveAccessResolver
    {
        private readonly Dictionary<string, string[]> _permissions = new(StringComparer.Ordinal);

        public void Set(string tenant, string user, params string[] permissions) => _permissions[tenant + "/" + user] = permissions;

        public void Remove(string tenant, string user) => _permissions.Remove(tenant + "/" + user);

        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(
                _permissions.TryGetValue(tenantId + "/" + userId, out var permissions)
                    ? new EffectiveAccess(userId, tenantId, "e", "n", "u", [], [], [], permissions)
                    : null);
    }

    [Fact]
    public async Task ASubscriptionToSomeoneElsesRunEndsWhenTheUserLosesRunsManageAll()
    {
        var resolver = new MutableResolver();
        resolver.Set("t1", "watcher", LariPermissions.RunsManageAll);
        var watcher = new HubAccessWatcher(resolver, recheckInterval: Timeout.InfiniteTimeSpan);
        var context = new Context("c1", "t1", "watcher");
        watcher.Register(context);
        using var ticket = watcher.TrackRunSubscription(context, runOwnerUserId: "owner");

        await watcher.RecheckAsync("t1");
        Assert.False(ticket.Token.IsCancellationRequested);

        resolver.Set("t1", "watcher", LariPermissions.RunsExecute); // downgraded, still active
        var closed = await watcher.RecheckAsync("t1");

        Assert.Equal(0, closed); // the connection stays: only the subscription ends
        Assert.True(ticket.Token.IsCancellationRequested);
        Assert.True(ticket.Revoked);
        Assert.False(context.Aborted);
    }

    [Fact]
    public async Task TheOwnerOfARunKeepsFollowingItAfterADowngrade()
    {
        var resolver = new MutableResolver();
        resolver.Set("t1", "owner", LariPermissions.RunsExecute);
        var watcher = new HubAccessWatcher(resolver, recheckInterval: Timeout.InfiniteTimeSpan);
        var context = new Context("c1", "t1", "owner");
        using var ticket = watcher.TrackRunSubscription(context, runOwnerUserId: "owner");

        await watcher.RecheckAsync(null);

        Assert.False(ticket.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ADeactivatedUserLosesTheConnectionAndTheSubscription()
    {
        var resolver = new MutableResolver();
        resolver.Set("t1", "u", LariPermissions.RunsManageAll);
        var watcher = new HubAccessWatcher(resolver, recheckInterval: Timeout.InfiniteTimeSpan);
        var context = new Context("c1", "t1", "u");
        watcher.Register(context);
        using var ticket = watcher.TrackRunSubscription(context, "owner");

        resolver.Remove("t1", "u");
        await watcher.RecheckAsync("t1");

        Assert.True(context.Aborted);
        Assert.True(ticket.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task WithoutAnAccessCacheATimerStillRechecksWhileASubscriptionExists()
    {
        var resolver = new MutableResolver();
        resolver.Set("t1", "watcher", LariPermissions.RunsManageAll);
        using var watcher = new HubAccessWatcher(resolver, notifier: null, logger: null, recheckInterval: TimeSpan.FromMilliseconds(20));
        var context = new Context("c1", "t1", "watcher");
        using var ticket = watcher.TrackRunSubscription(context, "owner");

        resolver.Set("t1", "watcher", LariPermissions.RunsExecute);

        var until = DateTime.UtcNow.AddSeconds(5);
        while (!ticket.Token.IsCancellationRequested && DateTime.UtcNow < until)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(ticket.Revoked);
    }

    [Fact]
    public void ADisposedSubscriptionAndAClosedConnectionAreForgotten()
    {
        var watcher = new HubAccessWatcher(new MutableResolver(), recheckInterval: Timeout.InfiniteTimeSpan);
        var context = new Context("c1", "t1", "u");
        var first = watcher.TrackRunSubscription(context, "owner");
        var second = watcher.TrackRunSubscription(context, "owner");
        Assert.Equal(2, watcher.Subscriptions);

        first.Dispose();
        Assert.Equal(1, watcher.Subscriptions);

        watcher.Unregister("c1");
        Assert.Equal(0, watcher.Subscriptions);
        second.Dispose();
    }

    private sealed class ThrowingResolver : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("stores down");
    }
}
