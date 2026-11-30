namespace Lari.AI.Channels.Grpc.Application;

/// <summary>
/// Domain-level failure raised by request validation or endpoint planning.
/// The gRPC transport maps <see cref="Code"/> onto a gRPC status.
/// </summary>
public sealed class GrpcChannelException(string code, string message) : Exception(message)
{
    /// <summary>One of the <see cref="GrpcChannelErrorCodes"/> values.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Error codes carried by <see cref="GrpcChannelException"/>. The transport maps <see cref="InvalidRequest"/> to
/// <c>InvalidArgument</c>, <see cref="EndpointNotFound"/> to <c>NotFound</c>, <see cref="StreamingDisabled"/> to
/// <c>FailedPrecondition</c> and every other code to <c>Internal</c>.
/// </summary>
public static class GrpcChannelErrorCodes
{
    /// <summary>The request is malformed or fails validation.</summary>
    public const string InvalidRequest = "invalid_request";
    /// <summary>The named endpoint is not registered.</summary>
    public const string EndpointNotFound = "endpoint_not_found";
    /// <summary>Streaming execution is turned off in <c>GrpcChannelOptions.EnableStreaming</c>.</summary>
    public const string StreamingDisabled = "streaming_disabled";
    /// <summary>Execution failed; maps to the gRPC <c>Internal</c> status.</summary>
    public const string ExecutionFailed = "execution_failed";
}
