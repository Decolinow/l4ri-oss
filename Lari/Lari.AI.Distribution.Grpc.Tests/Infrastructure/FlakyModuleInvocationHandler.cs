using System.Runtime.CompilerServices;
using Grpc.Core;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Grpc.Tests.Infrastructure;

/// <summary>
/// Wraps another <see cref="IModuleInvocationHandler"/> and fails the first
/// N unary / M streaming calls with a caller-selected
/// <see cref="RpcException"/> status — used to exercise the Phase 4.3
/// bounded-retry path deterministically over a real (loopback) transport,
/// since a server handler throwing <see cref="RpcException"/> surfaces the
/// same status code to the client.
/// When <c>failAfterAccepting</c> is set, the failing unary calls are first
/// executed by the inner handler (the worker accepted and committed the
/// request) and only then does the transport report the transient status,
/// which models a deadline or disconnect firing after the request was received.
/// </summary>
internal sealed class FlakyModuleInvocationHandler : IModuleInvocationHandler
{
    private readonly IModuleInvocationHandler _inner;
    private readonly StatusCode _failureStatus;
    private readonly int _unaryFailures;
    private readonly int _streamFailures;
    private readonly bool _failAfterAccepting;
    private int _unaryCalls;
    private int _streamCalls;

    public FlakyModuleInvocationHandler(
        IModuleInvocationHandler inner,
        StatusCode failureStatus,
        int unaryFailures,
        int streamFailures = 0,
        bool failAfterAccepting = false)
    {
        _inner = inner;
        _failureStatus = failureStatus;
        _unaryFailures = unaryFailures;
        _streamFailures = streamFailures;
        _failAfterAccepting = failAfterAccepting;
    }

    public string Capability => _inner.Capability;

    public int UnaryCalls => Volatile.Read(ref _unaryCalls);
    public int StreamCalls => Volatile.Read(ref _streamCalls);

    public async Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _unaryCalls);
        if (call <= _unaryFailures)
        {
            if (_failAfterAccepting)
            {
                await _inner.HandleAsync(request, cancellationToken);
            }

            throw new RpcException(new Status(_failureStatus, "Simulated transient transport failure."));
        }

        return await _inner.HandleAsync(request, cancellationToken);
    }

    public async IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _streamCalls);
        if (call <= _streamFailures)
        {
            throw new RpcException(new Status(_failureStatus, "Simulated transient transport failure."));
        }

        await foreach (var chunk in _inner.HandleStreamAsync(request, cancellationToken))
        {
            yield return chunk;
        }
    }
}
