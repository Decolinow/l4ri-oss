using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Distribution.Memory.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Memory.Tests;

/// <summary>
/// Phase 3.2 (the distribution contract): the
/// control-plane side <see cref="RemoteMemoryResultRanker"/> — target
/// resolution, claim signing, dispatch, and response mapping — exercised
/// over a loopback client directly against the real
/// <see cref="MemoryRankInvocationHandler"/> so the request/response
/// mapping is proven end to end without a network.
/// </summary>
public sealed class RemoteMemoryResultRankerTests
{
    private const string TenantId = "tenant-a";
    private const string ServiceToken = "cluster-a-token";

    [Fact]
    public void Strategy_AdvertisesTheWeightedFusionPilotRanker()
        => Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, CreateHarness().Service.Strategy);

    [Fact]
    public async Task RankAsync_StopsWaitingForTheWorkerWhenTheSearchIsCancelled()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            "cluster-a", "memory", new Uri("https://memory-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var service = new RemoteMemoryResultRanker(
            TenantId, new InMemoryDistributionTenantBindingStore(), catalog, new TenantClaimSigner(), new SilentClient());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var ranking = ((IQueryAwareMemoryResultRanker)service).RankAsync(EmptyResults, Policy(), "query", cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ranking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Rank_WithNoExplicitBinding_DispatchesToTheDefaultTarget()
    {
        var (service, ranker, catalog, _, client) = CreateHarness();
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["vector-a"] = [Result("m-1", score: 0.9)],
        };

        var ranked = service.Rank(results, Policy());

        Assert.Single(ranked);
        Assert.Equal("m-1", ranked[0].Id);
        Assert.Single(client.Requests);
        Assert.Equal("cluster-a", catalog.GetDefault("memory")!.Name);
        Assert.Equal("rank", client.Requests[0].Operation);
        Assert.Equal(TenantId, client.Requests[0].TenantId);
        Assert.True((await new TenantClaimSigner().VerifyAsync(client.Requests[0].Claim, ServiceToken, TestContext.Current.CancellationToken)).IsValid);
    }

    [Fact]
    public async Task Rank_WithAnExplicitBinding_DispatchesToTheBoundTarget()
    {
        var (service, ranker, catalog, bindingStore, client) = CreateHarness();
        catalog.Register(new DistributionTarget(
            "cluster-b", "memory", new Uri("https://memory-worker-b:5443"),
            DistributionAuthMode.ServiceToken, "cluster-b-token", IsDefault: false, TimeSpan.FromSeconds(30)));
        await bindingStore.UpsertAsync(
            new DistributionTenantBinding(TenantId, "memory", "cluster-b", DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        // The loopback client ignores which target it was called with (it always
        // calls the same handler), but the claim it captures proves which
        // ServiceToken RemoteMemoryResultRanker actually resolved and signed with.
        service.Rank(EmptyResults, Policy());

        var claim = client.Requests.Single().Claim;
        Assert.True((await new TenantClaimSigner().VerifyAsync(claim, "cluster-b-token", TestContext.Current.CancellationToken)).IsValid);
        Assert.False((await new TenantClaimSigner().VerifyAsync(claim, ServiceToken, TestContext.Current.CancellationToken)).IsValid);
    }

    [Fact]
    public void Rank_PassesTheRawResultsAndPolicyThroughToTheWorker()
    {
        var (service, ranker, _, _, client) = CreateHarness();
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["vector-a"] = [Result("m-1", score: 0.9), Result("m-2", score: 0.2)],
        };

        var ranked = service.Rank(results, Policy(FinalTopK: 1));

        Assert.Equal(new[] { "m-1" }, ranked.Select(r => r.Id));
        Assert.Equal(new[] { "m-1", "m-2" }, ranker.LastRanked);
        Assert.Equal(1, ranker.LastPolicy!.FinalTopK);
    }

    [Fact]
    public void Rank_WhenNoTargetIsConfiguredAtAll_ThrowsDistributionTargetNotFoundException()
    {
        var catalog = new InMemoryDistributionTargetCatalog(); // no targets registered
        var bindingStore = new InMemoryDistributionTenantBindingStore();
        var ranker = new FakeMemoryResultRanker();
        var handler = new MemoryRankInvocationHandler(ranker);
        var client = new LoopbackModuleInvocationClient(handler);
        var service = new RemoteMemoryResultRanker(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);

        Assert.Throws<DistributionTargetNotFoundException>(() => service.Rank(EmptyResults, Policy()));
    }

    [Fact]
    public void Rank_WhenTheWorkerReturnsAFailure_ThrowsDistributionExceptionWithTheErrorDetails()
    {
        var (service, ranker, _, _, _) = CreateHarness();
        ranker.ThrowOnRank = new InvalidOperationException("rankers unavailable");

        var ex = Assert.Throws<DistributionException>(() => service.Rank(EmptyResults, Policy()));

        Assert.Contains("rankers unavailable", ex.Message);
    }

    [Fact]
    public void Rank_DoesNotDeadlockWhenTheCallerHasASynchronizationContextThatNeverPumps()
    {
        // Rank is synchronous (IMemoryResultRanker), so it blocks on the async
        // dispatch. Continuations must not be posted back to the caller's
        // SynchronizationContext, or a UI-style thread blocked in Rank would
        // never resume. This context never runs posted work, mirroring such a
        // thread.
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            "cluster-a", "memory", new Uri("https://memory-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var handler = new MemoryRankInvocationHandler(new FakeMemoryResultRanker());
        var client = new YieldingInvocationClient(new LoopbackModuleInvocationClient(handler));
        var service = new RemoteMemoryResultRanker(
            TenantId, new InMemoryDistributionTenantBindingStore(), catalog, new TenantClaimSigner(), client);

        Exception? failure = null;
        var completed = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverPumpingSynchronizationContext());
            try
            {
                service.Rank(EmptyResults, Policy());
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true,
        };

        worker.Start();

        Assert.True(
            completed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "Rank did not return: its continuation was posted to the caller's SynchronizationContext.");
        Assert.Null(failure);
    }

    /// <summary>
    /// Forces a genuinely asynchronous completion before delegating. Its own
    /// continuations avoid the caller's context so that only the ranker's
    /// await behaviour is under test.
    /// </summary>
    private sealed class YieldingInvocationClient(IModuleInvocationClient inner) : IModuleInvocationClient
    {
        public async Task<ModuleInvocationResponse> InvokeAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false);
            return await inner.InvokeAsync(target, request, cancellationToken).ConfigureAwait(false);
        }

        public IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => inner.InvokeStreamAsync(target, request, cancellationToken);
    }

    /// <summary>Accepts posted work and never runs it, like a thread blocked in a synchronous wait.</summary>
    private sealed class NeverPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> EmptyResults =
        new Dictionary<string, IReadOnlyList<MemorySearchResult>>();

    private static MemorySearchResult Result(string id, double score)
        => new(id, $"content of {id}", score, "session-1", "category", 3, "reason", DateTimeOffset.UtcNow);

    private static MemoryRankingPolicy Policy(int FinalTopK = 5)
        => MemoryRankingPolicy.CreateDefault(TenantId) with { FinalTopK = FinalTopK };

    private static (
        RemoteMemoryResultRanker Service,
        FakeMemoryResultRanker Ranker,
        InMemoryDistributionTargetCatalog Catalog,
        InMemoryDistributionTenantBindingStore BindingStore,
        LoopbackModuleInvocationClient Client) CreateHarness()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            "cluster-a", "memory", new Uri("https://memory-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var bindingStore = new InMemoryDistributionTenantBindingStore();
        var ranker = new FakeMemoryResultRanker();
        var handler = new MemoryRankInvocationHandler(ranker);
        var client = new LoopbackModuleInvocationClient(handler);
        var service = new RemoteMemoryResultRanker(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);

        return (service, ranker, catalog, bindingStore, client);
    }

    private sealed class SilentClient : IModuleInvocationClient
    {
        public async Task<ModuleInvocationResponse> InvokeAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
