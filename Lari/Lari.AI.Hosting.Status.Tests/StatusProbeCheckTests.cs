using System.Net;
using Lari.AI.Hosting.Status;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>
/// The probes of the System status screen against fake dependencies: healthy, unhealthy and timeout, and that no result names a
/// server, a user or a URL. The hostile exception messages below stand for what a real client puts in its errors.
/// </summary>
public sealed class StatusProbeCheckTests
{
    private const string Leak = "db-user:s3cr3t@internal-host.example:6334 http://internal-host.example/path";
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HealthCheckResult> Run(IHealthCheck check) => check.CheckHealthAsync(new HealthCheckContext(), Ct);

    private static void AssertNoLeak(HealthCheckResult result)
    {
        var text = (result.Description ?? string.Empty) + (result.Exception?.Message ?? string.Empty);
        Assert.DoesNotContain("internal-host", text);
        Assert.DoesNotContain("s3cr3t", text);
        Assert.DoesNotContain("db-user", text);
        Assert.DoesNotContain("://", text);
        Assert.Null(result.Exception);
    }

    // ----- Redis

    [Fact]
    public async Task Redis_Healthy_Unhealthy_AndTimeout()
    {
        var healthy = await Run(new RedisStatusHealthCheck(_ => Task.FromResult(TimeSpan.FromMilliseconds(2))));
        Assert.Equal(HealthStatus.Healthy, healthy.Status);

        var down = await Run(new RedisStatusHealthCheck(_ => throw new InvalidOperationException(Leak)));
        Assert.Equal(HealthStatus.Unhealthy, down.Status);
        AssertNoLeak(down);

        var hung = await Run(new RedisStatusHealthCheck(_ => new TaskCompletionSource<TimeSpan>().Task, Short));
        Assert.Equal(HealthStatus.Unhealthy, hung.Status);
        Assert.Contains("in time", hung.Description);
        AssertNoLeak(hung);
    }

    // ----- Qdrant

    [Fact]
    public async Task Qdrant_ShowsTheServerVersion_AndHidesEveryFailureDetail()
    {
        var healthy = await Run(new QdrantStatusHealthCheck(_ => Task.FromResult<string?>("1.20.2")));
        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal("v1.20.2", healthy.Description);

        var down = await Run(new QdrantStatusHealthCheck(_ => throw new HttpRequestException(Leak)));
        Assert.Equal(HealthStatus.Unhealthy, down.Status);
        AssertNoLeak(down);

        var hung = await Run(new QdrantStatusHealthCheck(_ => new TaskCompletionSource<string?>().Task, Short));
        Assert.Equal(HealthStatus.Unhealthy, hung.Status);
        AssertNoLeak(hung);
    }

    // ----- Neo4j

    [Fact]
    public async Task Neo4j_ShowsTheServerVersion_AndHidesEveryFailureDetail()
    {
        var healthy = await Run(new Neo4jStatusHealthCheck(_ => Task.FromResult<string?>("5.26.1")));
        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal("v5.26.1", healthy.Description);

        var noVersion = await Run(new Neo4jStatusHealthCheck(_ => Task.FromResult<string?>(null)));
        Assert.Equal(HealthStatus.Healthy, noVersion.Status);

        var down = await Run(new Neo4jStatusHealthCheck(_ => throw new InvalidOperationException(Leak)));
        Assert.Equal(HealthStatus.Unhealthy, down.Status);
        AssertNoLeak(down);

        var hung = await Run(new Neo4jStatusHealthCheck(_ => new TaskCompletionSource<string?>().Task, Short));
        Assert.Equal(HealthStatus.Unhealthy, hung.Status);
        AssertNoLeak(hung);
    }

    // ----- Object storage

    private sealed class FakeStorage(Func<string, Task<bool>> exists) : IObjectStorage
    {
        public string ProviderName => "storage-fake";

        public List<string> Probed { get; } = [];

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        {
            Probed.Add(key);
            return exists(key);
        }

        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task Storage_ProbesAFixedMissingKey_AndNeverWrites()
    {
        var storage = new FakeStorage(_ => Task.FromResult(false));

        var healthy = await Run(new StorageStatusHealthCheck(() => StorageProbeTarget.From(storage)));

        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(["lari-status-probe-missing"], storage.Probed);
        Assert.Equal("Provider storage-fake", healthy.Description);
    }

    [Fact]
    public async Task Storage_UnhealthyTimeoutAndAMissingProvider()
    {
        var down = await Run(new StorageStatusHealthCheck(() => StorageProbeTarget.From(new FakeStorage(_ => throw new IOException(Leak)))));
        Assert.Equal(HealthStatus.Unhealthy, down.Status);
        AssertNoLeak(down);

        var hung = await Run(new StorageStatusHealthCheck(() => StorageProbeTarget.From(new FakeStorage(_ => new TaskCompletionSource<bool>().Task)), Short));
        Assert.Equal(HealthStatus.Unhealthy, hung.Status);
        AssertNoLeak(hung);

        var missing = await Run(new StorageStatusHealthCheck(() => null));
        Assert.Equal(HealthStatus.Unhealthy, missing.Status);
        Assert.Contains("not registered", missing.Description);
    }

    // ----- Loki and Prometheus

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        public List<bool> HadAuthorization { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            HadAuthorization.Add(request.Headers.Authorization is not null);
            return respond(request, cancellationToken);
        }
    }

    private static HttpReadyStatusHealthCheck Http(FakeHandler handler, TimeSpan? timeout = null)
        => new("Loki", new HttpClient(handler), new Uri("http://loki.internal:3100/ready"), timeout);

    [Fact]
    public async Task Http_200IsHealthy_AndTheRequestCarriesNoCredentials()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        var result = await Run(Http(handler));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("Loki is ready", result.Description);
        Assert.Equal("/ready", Assert.Single(handler.Requests)!.AbsolutePath);
        Assert.False(Assert.Single(handler.HadAuthorization));
    }

    [Fact]
    public async Task Http_503IsUnhealthyAndNamesOnlyTheStatusCode()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var result = await Run(Http(handler));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Loki answered HTTP 503", result.Description);
        AssertNoLeak(result);
    }

    [Fact]
    public async Task Http_ConnectionFailureAndADelayBeyondTheTimeoutAreUnhealthyWithoutDetail()
    {
        var down = await Run(Http(new FakeHandler((_, _) => throw new HttpRequestException(Leak))));
        Assert.Equal(HealthStatus.Unhealthy, down.Status);
        Assert.Equal("Loki is not reachable", down.Description);
        AssertNoLeak(down);

        var slow = await Run(Http(new FakeHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), Short));
        Assert.Equal(HealthStatus.Unhealthy, slow.Status);
        Assert.Contains("in time", slow.Description);
    }

    [Theory]
    [InlineData("http://prometheus:9090", "http://prometheus:9090/-/ready")]
    [InlineData("http://prometheus:9090/", "http://prometheus:9090/-/ready")]
    [InlineData("https://user:pw@prom.example.com/base/?token=x#frag", "https://prom.example.com/base/-/ready")]
    public void ReadyUrl_KeepsTheBaseAndDropsUserInfoQueryAndFragment(string baseUrl, string expected)
        => Assert.Equal(expected, HttpReadyStatusHealthCheck.ReadyUrl(baseUrl, "/-/ready")!.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://host/")]
    public void ReadyUrl_IsNullForAnythingThatIsNotAnHttpUrl(string? baseUrl)
        => Assert.Null(HttpReadyStatusHealthCheck.ReadyUrl(baseUrl, "/ready"));
}
