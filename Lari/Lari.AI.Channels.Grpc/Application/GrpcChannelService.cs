using Grpc.Core;
using Lari.AI.Channels.Grpc.Protos;

namespace Lari.AI.Channels.Grpc.Application;

/// <summary>
/// Thin gRPC transport adapter. Owns no execution logic — it validates status
/// mapping and delegates everything to <see cref="GrpcChannelApplicationService"/>.
/// </summary>
public sealed class GrpcChannelService(GrpcChannelApplicationService application) : GrpcChannel.GrpcChannelBase
{
    private readonly GrpcChannelApplicationService _application = application;

    /// <summary>Handles the unary <c>Execute</c> RPC.</summary>
    /// <remarks>A <see cref="GrpcChannelException"/> is turned into an <see cref="RpcException"/> with the mapped status; an authentication failure surfaces as <c>Unauthenticated</c>.</remarks>
    /// <param name="request">The RPC request.</param>
    /// <param name="context">The call context.</param>
    /// <returns>The aggregated execution response.</returns>
    public override async Task<GrpcExecuteResponse> Execute(
        GrpcExecuteRequest request,
        ServerCallContext context)
    {
        try
        {
            return await _application.ExecuteAsync(
                request, context, context.CancellationToken).ConfigureAwait(false);
        }
        catch (GrpcChannelException exception)
        {
            throw ToRpcException(exception);
        }
    }

    /// <summary>Handles the server-streaming <c>ExecuteStream</c> RPC by writing each event to the response stream.</summary>
    /// <remarks>Errors are mapped like <see cref="Execute"/>; a failure after streaming started also ends the call with that status.</remarks>
    /// <param name="request">The RPC request.</param>
    /// <param name="responseStream">The stream the events are written to.</param>
    /// <param name="context">The call context.</param>
    public override async Task ExecuteStream(
        GrpcExecuteRequest request,
        IServerStreamWriter<GrpcStreamEvent> responseStream,
        ServerCallContext context)
    {
        try
        {
            await foreach (var streamEvent in _application.ExecuteStreamAsync(
                               request, context, context.CancellationToken).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(streamEvent).ConfigureAwait(false);
            }
        }
        catch (GrpcChannelException exception)
        {
            throw ToRpcException(exception);
        }
    }

    /// <summary>Handles the <c>ListEndpoints</c> RPC. The caller must be authenticated; the tenant itself is not used.</summary>
    /// <param name="request">The empty request.</param>
    /// <param name="context">The call context.</param>
    /// <returns>The registered endpoints.</returns>
    public override async Task<GrpcListEndpointsResponse> ListEndpoints(
        GrpcListEndpointsRequest request,
        ServerCallContext context)
    {
        await _application.ResolveTenantAsync(context, context.CancellationToken).ConfigureAwait(false);
        return _application.ListEndpoints();
    }

    /// <summary>Handles the <c>GetEndpointMetadata</c> RPC. The caller must be authenticated; an unknown endpoint yields <c>NotFound</c>.</summary>
    /// <param name="request">The request naming the endpoint.</param>
    /// <param name="context">The call context.</param>
    /// <returns>The endpoint description.</returns>
    public override async Task<GrpcEndpointMetadataResponse> GetEndpointMetadata(
        GrpcEndpointMetadataRequest request,
        ServerCallContext context)
    {
        await _application.ResolveTenantAsync(context, context.CancellationToken).ConfigureAwait(false);

        try
        {
            return _application.GetEndpointMetadata(request.EndpointName);
        }
        catch (GrpcChannelException exception)
        {
            throw ToRpcException(exception);
        }
    }

    private static RpcException ToRpcException(GrpcChannelException exception)
        => new(new Status(StatusCodeFrom(exception.Code), exception.Message));

    private static StatusCode StatusCodeFrom(string code)
        => code switch
        {
            GrpcChannelErrorCodes.InvalidRequest => StatusCode.InvalidArgument,
            GrpcChannelErrorCodes.EndpointNotFound => StatusCode.NotFound,
            GrpcChannelErrorCodes.StreamingDisabled => StatusCode.FailedPrecondition,
            _ => StatusCode.Internal
        };
}
