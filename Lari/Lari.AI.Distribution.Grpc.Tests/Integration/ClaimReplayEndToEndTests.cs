using System.Collections.Concurrent;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Integration;

/// <summary>
/// Shared claim replay state over real gRPC: two worker hosts (two replicas) share one
/// fake <see cref="IClaimReplayStore"/>, and a store outage fails closed.
/// </summary>
public sealed class ClaimReplayEndToEndTests
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_duplicate_claim_sent_to_a_second_replica_sharing_the_store_is_rejected()
    {
        var store = new FakeSharedStore();
        await using var replicaA = await WorkerHost.StartAsync(store);
        await using var replicaB = await WorkerHost.StartAsync(store);
        var request = CreateRequest("hello");

        var first = await replicaA.Client.InvokeAsync(request, cancellationToken: Ct);
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await replicaB.Client.InvokeAsync(request, cancellationToken: Ct));

        Assert.True(first.Success);
        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
        Assert.Contains("replay", exception.Status.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, replicaA.Handler.Invocations + replicaB.Handler.Invocations);
    }

    [Fact]
    public async Task A_restarted_replica_on_the_same_store_still_rejects_the_duplicate_claim()
    {
        var store = new FakeSharedStore();
        var request = CreateRequest("hello");
        await using (var before = await WorkerHost.StartAsync(store))
        {
            Assert.True((await before.Client.InvokeAsync(request, cancellationToken: Ct)).Success);
        }

        await using var afterRestart = await WorkerHost.StartAsync(store);
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await afterRestart.Client.InvokeAsync(request, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
        Assert.Equal(0, afterRestart.Handler.Invocations);
    }

    [Fact]
    public async Task A_store_outage_fails_closed_with_unavailable_and_an_audit_entry()
    {
        var store = new FakeSharedStore { Failing = true };
        var audit = new RecordingSecurityAuditStore();
        await using var worker = await WorkerHost.StartAsync(store, audit);
        var request = CreateRequest("hello");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await worker.Client.InvokeAsync(request, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
        Assert.Equal(0, worker.Handler.Invocations);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(SecurityAuditAction.ModuleInvocationFailed, entry.Action);
        Assert.Contains("ClaimReplayStoreUnavailable", entry.Detail);
    }

    [Fact]
    public async Task A_claim_consumed_before_the_store_failed_is_not_accepted_on_a_retry_after_recovery()
    {
        var store = new FakeSharedStore();
        await using var worker = await WorkerHost.StartAsync(store);
        var request = CreateRequest("hello");

        Assert.True((await worker.Client.InvokeAsync(request, cancellationToken: Ct)).Success);

        store.Failing = true;
        var outage = await Assert.ThrowsAsync<RpcException>(async () =>
            await worker.Client.InvokeAsync(request, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unavailable, outage.StatusCode);

        store.Failing = false;
        var retry = await Assert.ThrowsAsync<RpcException>(async () =>
            await worker.Client.InvokeAsync(request, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, retry.StatusCode);
        Assert.Equal(1, worker.Handler.Invocations);
    }

    [Fact]
    public async Task Memory_mode_keeps_the_per_process_behavior_and_ignores_a_registered_shared_store()
    {
        var store = new FakeSharedStore();
        await using var replicaA = await WorkerHost.StartAsync(store, mode: "memory");
        await using var replicaB = await WorkerHost.StartAsync(store, mode: "memory");
        var request = CreateRequest("hello");

        Assert.True((await replicaA.Client.InvokeAsync(request, cancellationToken: Ct)).Success);
        Assert.True((await replicaB.Client.InvokeAsync(request, cancellationToken: Ct)).Success);
        var duplicate = await Assert.ThrowsAsync<RpcException>(async () =>
            await replicaA.Client.InvokeAsync(request, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, duplicate.StatusCode);
        Assert.Equal(0, store.Registrations);
    }

    private static DistInvokeRequest CreateRequest(string payload)
    {
        var claim = new TenantClaimSigner().Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        return new DistInvokeRequest
        {
            TenantId = "tenant-a",
            Capability = "retrieval",
            Operation = "search",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Payload = ByteString.CopyFrom(Encoding.UTF8.GetBytes(payload)),
            Claim = new DistTenantClaim
            {
                TenantId = claim.TenantId,
                Capability = claim.Capability,
                Operation = claim.Operation,
                TargetName = claim.TargetName,
                ExpiresAt = claim.ExpiresAt.ToString("O"),
                Nonce = claim.Nonce,
                Signature = claim.Signature,
            },
        };
    }

    private sealed class FakeSharedStore : IClaimReplayStore
    {
        private readonly ConcurrentDictionary<string, byte> _seen = new();

        public volatile bool Failing;
        public int Registrations => _seen.Count;

        public ValueTask<bool> TryRegisterAsync(
            string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
            => Failing
                ? throw new IOException("replay store down")
                : ValueTask.FromResult(_seen.TryAdd($"{scope}:{nonce}", 0));
    }

    private sealed class CountingHandler : IModuleInvocationHandler
    {
        private int _invocations;

        public string Capability => "retrieval";
        public int Invocations => Volatile.Read(ref _invocations);

        public Task<ModuleInvocationResponse> HandleAsync(
            ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invocations);
            return Task.FromResult(ModuleInvocationResponse.Ok(request.CorrelationId, Encoding.UTF8.GetBytes("ok")));
        }

        public async IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
            ModuleInvocationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class WorkerHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly GrpcChannelConnection _channel;

        private WorkerHost(WebApplication app, GrpcChannelConnection channel, CountingHandler handler)
        {
            _app = app;
            _channel = channel;
            Handler = handler;
            Client = new ModuleInvocation.ModuleInvocationClient(channel);
        }

        public CountingHandler Handler { get; }
        public ModuleInvocation.ModuleInvocationClient Client { get; }

        public static async Task<WorkerHost> StartAsync(
            IClaimReplayStore store, ISecurityAuditStore? audit = null, string mode = "shared")
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
                ["Modules:distribution-control-plane:Capability"] = "retrieval",
                ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
                ["Modules:distribution-control-plane:ServiceToken"] = ServiceToken,
                ["Modules:distribution-grpc:ClaimReplayStore"] = mode,
            });
            builder.Services.AddSingleton(store);
            if (audit is not null)
            {
                builder.Services.AddSingleton<ISecurityAuditStore>(audit);
            }

            builder.Services.AddDistributionModuleWorker(builder.Configuration);

            var app = builder.Build();
            app.MapDistributionModuleWorker();
            var handler = new CountingHandler();
            app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>().Register(handler);
            await app.StartAsync(Ct);

            var channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = app.GetTestServer().CreateHandler(),
            });
            return new WorkerHost(app, channel, handler);
        }

        public async ValueTask DisposeAsync()
        {
            _channel.Dispose();
            await _app.DisposeAsync();
        }
    }
}
