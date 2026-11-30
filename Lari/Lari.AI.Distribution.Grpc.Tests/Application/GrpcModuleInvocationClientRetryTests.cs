using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

/// <summary>
/// Phase 4.3 (the distribution contract): the
/// control-plane dispatch client retries <em>transient</em> transport
/// failures with exponential backoff, bounded by
/// <see cref="DistributionTransportOptions.MaxRetryAttempts"/>, and keeps
/// the retries inside the target's per-call deadline. A server handler
/// throwing <see cref="RpcException"/> surfaces the same status to the client,
/// so these tests exercise the real loopback transport rather than a fake.
/// </summary>
public sealed class GrpcModuleInvocationClientRetryTests
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";

    [Fact]
    public async Task InvokeAsync_TransientFailuresThenSuccess_RetriesWithinTheBoundAndSucceeds()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 2);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var response = await client.InvokeAsync(
            CreateTarget(callTimeout: TimeSpan.FromSeconds(5)), CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Equal(3, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_TransientFailuresThenSuccess_RecordsASingleSucceededAuditEntry()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 1);
        await using var workerApp = await StartWorkerAsync(flaky);

        var auditStore = new RecordingSecurityAuditStore();
        var client = CreateClient(
            workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10), auditStore);

        var response = await client.InvokeAsync(
            CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var entry = Assert.Single(auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ModuleInvocationSucceeded, entry.Action);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WhenRetriesAreExhausted_SurfacesTheLastTransientFailure()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
        Assert.Equal(3, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WhenRetriesAreExhausted_RecordsASingleFailedAuditEntry()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var auditStore = new RecordingSecurityAuditStore();
        var client = CreateClient(
            workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10), auditStore);

        await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken));

        // Retries never create one audit entry per attempt — only the terminal outcome.
        var entry = Assert.Single(auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ModuleInvocationFailed, entry.Action);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_NonTransientFailure_IsNotRetried()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.NotFound, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
        Assert.Equal(1, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeStream_TransientFailure_IsNotRetried()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 0, streamFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var stream = client.InvokeStreamAsync(CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken);
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await foreach (var _ in stream)
            {
                // Consume the stream fully so the failure surfaces.
            }
        });

        Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
        Assert.Equal(1, flaky.StreamCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WriteWhoseWorkerAcceptedThenDeadlineExceeded_IsAttemptedOnce()
    {
        // The worker commits the write, then the deadline fires before the reply
        // reaches the caller. Re-sending a write here would duplicate its effect.
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"),
            StatusCode.DeadlineExceeded,
            unaryFailures: 1,
            failAfterAccepting: true);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 3, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(
                CreateTarget(), CreateRequest(isIdempotent: false), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.DeadlineExceeded, exception.StatusCode);
        Assert.Equal(1, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WriteWithUnavailable_IsAttemptedOnce()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 3, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(
                CreateTarget(), CreateRequest(isIdempotent: false), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
        Assert.Equal(1, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_IdempotentReadThatWorkerAcceptedThenDeadlineExceeded_IsRetried()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"),
            StatusCode.DeadlineExceeded,
            unaryFailures: 1,
            failAfterAccepting: true);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var response = await client.InvokeAsync(
            CreateTarget(), CreateRequest(isIdempotent: true), TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Equal(2, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WhenRetriesAreDisabled_MakesOnlyOneAttempt()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        var client = CreateClient(workerApp, maxRetryAttempts: 0, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(CreateTarget(), CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(1, flaky.UnaryCalls);
        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_WhenTheRetryDelayWouldBreachTheCallDeadline_DoesNotRetry()
    {
        var flaky = new FlakyModuleInvocationHandler(
            new FakeModuleInvocationHandler("retrieval"), StatusCode.Unavailable, unaryFailures: 5);
        await using var workerApp = await StartWorkerAsync(flaky);

        // The 60s backoff cannot fit inside the target's 2s call deadline, so
        // the client must surface the transient failure instead of sleeping
        // past the deadline — this is what keeps a logical call bounded.
        var client = CreateClient(workerApp, maxRetryAttempts: 2, retryBaseDelay: TimeSpan.FromSeconds(60));

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(
                CreateTarget(callTimeout: TimeSpan.FromSeconds(2)), CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
        Assert.Equal(1, flaky.UnaryCalls);
        client.Dispose();
    }

    private static GrpcModuleInvocationClient CreateClient(
        WebApplication workerApp,
        int maxRetryAttempts,
        TimeSpan retryBaseDelay,
        RecordingSecurityAuditStore? auditStore = null)
    {
        var options = Options.Create(new DistributionTransportOptions
        {
            MaxRetryAttempts = maxRetryAttempts,
            RetryBaseDelay = retryBaseDelay,
        });

        return new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = workerApp.GetTestServer().CreateHandler(),
            }),
            auditStores: auditStore is null ? null : [auditStore],
            options: options);
    }

    private static async Task<WebApplication> StartWorkerAsync(IModuleInvocationHandler handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
            ["Modules:distribution-control-plane:ServiceToken"] = ServiceToken,
        });

        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        var app = builder.Build();
        app.MapDistributionModuleWorker();
        app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>().Register(handler);

        await app.StartAsync();
        return app;
    }

    private static DistributionTarget CreateTarget(TimeSpan? callTimeout = null)
        => new(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.ServiceToken,
            ServiceToken, IsDefault: true, callTimeout ?? TimeSpan.FromSeconds(30));

    private static ModuleInvocationRequest CreateRequest(bool isIdempotent = true)
    {
        var claim = new TenantClaimSigner().Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        return new ModuleInvocationRequest(
            TenantId: "tenant-a",
            Capability: "retrieval",
            Operation: "search",
            CorrelationId: Guid.NewGuid().ToString("N"),
            Claim: claim,
            Payload: Encoding.UTF8.GetBytes("hello"),
            IsIdempotent: isIdempotent);
    }
}
