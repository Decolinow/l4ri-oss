using Grpc.Core;

namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>
/// Resolves the tenant identity for an incoming call. The resolved tenant is
/// always server-controlled (authenticated claims, trusted routing metadata, or
/// server-side configuration) — never freely chosen by the client.
/// </summary>
public interface IGrpcTenantResolver
{
    /// <summary>Authenticates the call and returns its tenant id.</summary>
    /// <param name="context">The server call context carrying the request headers.</param>
    /// <param name="cancellationToken">Token to cancel resolution.</param>
    /// <returns>The tenant bound to the caller.</returns>
    /// <exception cref="RpcException">The caller cannot be authenticated (<c>Unauthenticated</c>).</exception>
    ValueTask<string> ResolveAsync(
        ServerCallContext context,
        CancellationToken cancellationToken);
}
