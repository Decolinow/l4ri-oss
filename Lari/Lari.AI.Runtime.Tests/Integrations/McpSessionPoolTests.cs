using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.Mcp;
using System.Text.Json.Nodes;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations;

public sealed class McpSessionPoolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Server = Guid.NewGuid();

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class CountingFactory
    {
        public List<FakeClient> Created { get; } = [];

        public Task<IMcpClient> CreateAsync(CancellationToken cancellationToken)
        {
            var client = new FakeClient();
            lock (Created)
            {
                Created.Add(client);
            }

            return Task.FromResult<IMcpClient>(client);
        }
    }

    private sealed class FakeClient : IMcpClient
    {
        public int Disposed { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<McpTool>>([]);

        public Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, CancellationToken cancellationToken = default)
            => Task.FromResult(new McpToolCallResult(null, false, null));

        public Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<McpResource>>([]);

        public Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);

        public void Dispose() => Disposed++;
    }

    private static McpSessionKey Key(string tenant = "tenant-a", string fingerprint = "f1")
        => new(tenant, Server, fingerprint);

    [Fact]
    public async Task SameTenantAndServer_ReusesTheClient()
    {
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool();

        await using (var first = await pool.RentAsync(Key(), factory.CreateAsync, Ct))
        {
        }

        await using var second = await pool.RentAsync(Key(), factory.CreateAsync, Ct);

        Assert.Single(factory.Created);
        Assert.Same(factory.Created[0], second.Client);
    }

    [Fact]
    public async Task DifferentTenants_NeverShareAClient()
    {
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool();

        await using var a = await pool.RentAsync(Key("tenant-a"), factory.CreateAsync, Ct);
        await using var b = await pool.RentAsync(Key("tenant-b"), factory.CreateAsync, Ct);

        Assert.Equal(2, factory.Created.Count);
        Assert.NotSame(a.Client, b.Client);
    }

    [Fact]
    public async Task ChangedLaunchFingerprint_StartsANewClient()
    {
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool();

        await using (var first = await pool.RentAsync(Key(fingerprint: "old"), factory.CreateAsync, Ct))
        {
        }

        await using var second = await pool.RentAsync(Key(fingerprint: "rotated"), factory.CreateAsync, Ct);

        Assert.Equal(2, factory.Created.Count);
    }

    [Fact]
    public async Task AFailedCall_EvictsAndDisposesTheClient()
    {
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool();

        await using (var lease = await pool.RentAsync(Key(), factory.CreateAsync, Ct))
        {
            lease.MarkFaulted();
        }

        Assert.Equal(1, factory.Created[0].Disposed);
        Assert.Equal(0, pool.Count);
        await using var next = await pool.RentAsync(Key(), factory.CreateAsync, Ct);
        Assert.Equal(2, factory.Created.Count);
    }

    [Fact]
    public async Task IdleClients_AreDisposedAfterTheIdleTime()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool(TimeSpan.FromMinutes(5), clock: clock);
        await using (var idle = await pool.RentAsync(Key("tenant-a"), factory.CreateAsync, Ct))
        {
        }

        clock.Advance(TimeSpan.FromMinutes(6));
        await using var other = await pool.RentAsync(Key("tenant-b"), factory.CreateAsync, Ct);

        Assert.Equal(1, factory.Created[0].Disposed);
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task Dispose_DisposesEveryClient()
    {
        var factory = new CountingFactory();
        var pool = new McpSessionPool();
        await using (var a = await pool.RentAsync(Key("tenant-a"), factory.CreateAsync, Ct))
        {
        }

        await using (var b = await pool.RentAsync(Key("tenant-b"), factory.CreateAsync, Ct))
        {
        }

        await pool.DisposeAsync();

        Assert.All(factory.Created, client => Assert.Equal(1, client.Disposed));
    }

    [Fact]
    public async Task OneCallAtATimePerClient()
    {
        var factory = new CountingFactory();
        await using var pool = new McpSessionPool();
        var first = await pool.RentAsync(Key(), factory.CreateAsync, Ct);

        var second = pool.RentAsync(Key(), factory.CreateAsync, Ct).AsTask();
        await Task.Delay(200, Ct);
        Assert.False(second.IsCompleted);

        await first.DisposeAsync();
        await using var lease = await second;

        Assert.Same(factory.Created[0], lease.Client);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task AFailedCreate_LeavesNothingBehindAndCanBeRetried()
    {
        await using var pool = new McpSessionPool();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await pool.RentAsync(Key(), _ => throw new InvalidOperationException("no start"), Ct));

        Assert.Equal(0, pool.Count);
        var factory = new CountingFactory();
        await using var lease = await pool.RentAsync(Key(), factory.CreateAsync, Ct);
        Assert.Single(factory.Created);
    }
}
