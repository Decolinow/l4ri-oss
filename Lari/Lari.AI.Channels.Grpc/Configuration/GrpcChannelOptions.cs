namespace Lari.AI.Channels.Grpc.Configuration;

/// <summary>
/// Host options of the gRPC channel, bound from <c>Modules:grpc:*</c> with <c>GRPC_*</c> environment fallbacks (for example <c>GRPC_ENABLED</c>);
/// service tokens come only from <c>Modules:grpc:ServiceTokens</c>.
/// </summary>
public sealed class GrpcChannelOptions
{
    /// <summary>
    /// Disabled by default. When enabled, every call must present a service
    /// token and at least one entry must be configured in
    /// <see cref="ServiceTokens"/>; otherwise the channel refuses to start.
    /// </summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Server identity reported to clients (default <c>lari-grpc</c>; key <c>ServerName</c>). Stored in the options but not read by any code in this project.</summary>
    public string ServerName { get; set; } = "lari-grpc";
    /// <summary>Maximum inbound size in bytes (default 4 MiB; key <c>MaxReceiveMessageSize</c>; values of 0 or less are ignored). Applied to the gRPC server limit and checked against the UTF-8 size of the request <c>payload</c>.</summary>
    public int MaxReceiveMessageSize { get; set; } = 4 * 1024 * 1024;
    /// <summary>Maximum outbound message size in bytes (default 4 MiB; key <c>MaxSendMessageSize</c>; values of 0 or less are ignored). Applied to the gRPC server limit.</summary>
    public int MaxSendMessageSize { get; set; } = 4 * 1024 * 1024;
    /// <summary>Whether <c>ExecuteStream</c> is allowed (default <c>true</c>; key <c>EnableStreaming</c>). When <c>false</c>, streaming calls fail with <c>streaming_disabled</c>.</summary>
    public bool EnableStreaming { get; set; } = true;

    /// <summary>
    /// Service tokens that authenticate callers. Each token is bound to exactly
    /// one tenant; the tenant of a call is the tenant bound to its token.
    /// </summary>
    public List<GrpcServiceTokenOptions> ServiceTokens { get; set; } = [];
}
