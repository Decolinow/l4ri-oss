using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Lari.AI.Channels.Grpc.Configuration;

namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>
/// Authenticates every call with a service token sent in the
/// <c>authorization</c> metadata entry as <c>Bearer &lt;token&gt;</c>. The tenant
/// of the call is the tenant bound to the presented token. Client-supplied
/// tenant metadata is never consulted, so a caller cannot act for a tenant
/// other than the one its token is bound to.
/// </summary>
/// <remarks>
/// Tokens are compared as SHA-256 digests in constant time. Construction fails
/// (fail closed) when the channel is enabled without tokens, or when a token
/// entry is malformed or duplicated.
/// </remarks>
public sealed class ServiceTokenTenantResolver : IGrpcTenantResolver
{
    /// <summary>Lower-case name of the metadata entry carrying the token (<c>authorization</c>).</summary>
    public const string AuthorizationHeaderName = "authorization";

    private const string BearerScheme = "Bearer ";
    private const string UnauthenticatedMessage = "Missing or invalid service token.";

    private readonly IReadOnlyList<TokenBinding> _bindings;

    /// <summary>Builds the token table (SHA-256 digest per token) from the options.</summary>
    /// <param name="options">The channel options holding <c>ServiceTokens</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The channel is enabled without tokens, a tenant id is empty, an entry sets both or neither of <c>Token</c> and <c>TokenHash</c>, a hash is not a 64-character hex SHA-256 digest, or two entries have the same token.</exception>
    public ServiceTokenTenantResolver(GrpcChannelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Enabled && options.ServiceTokens.Count == 0)
        {
            throw new InvalidOperationException(
                "The gRPC channel is enabled but no service tokens are configured. " +
                "Configure Modules:grpc:ServiceTokens or disable the channel with Modules:grpc:Enabled=false.");
        }

        _bindings = BuildBindings(options.ServiceTokens);
    }

    /// <inheritdoc/>
    /// <remarks>Reads <c>authorization: Bearer &lt;token&gt;</c> (scheme case-insensitive) and compares its SHA-256 against every configured token in constant time. A missing, malformed or unknown token throws an <see cref="RpcException"/> with <c>Unauthenticated</c>.</remarks>
    public ValueTask<string> ResolveAsync(
        ServerCallContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var header = context.RequestHeaders.GetValue(AuthorizationHeaderName);
        if (!TryExtractToken(header, out var token))
        {
            throw Unauthenticated();
        }

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));

        // Compare against every binding without an early exit so timing does
        // not reveal which configured token (if any) matched.
        string? tenantId = null;
        foreach (var binding in _bindings)
        {
            if (CryptographicOperations.FixedTimeEquals(presentedHash, binding.TokenHash))
            {
                tenantId = binding.TenantId;
            }
        }

        if (tenantId is null)
        {
            throw Unauthenticated();
        }

        return ValueTask.FromResult(tenantId);
    }

    private static bool TryExtractToken(string? header, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrEmpty(header)
            || !header.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = header[BearerScheme.Length..].Trim();
        return token.Length > 0;
    }

    private static List<TokenBinding> BuildBindings(IEnumerable<GrpcServiceTokenOptions> entries)
    {
        var bindings = new List<TokenBinding>();

        foreach (var entry in entries)
        {
            var tenantId = entry.TenantId?.Trim();
            if (string.IsNullOrEmpty(tenantId))
            {
                throw new InvalidOperationException(
                    "Every gRPC service token entry requires a non-empty TenantId (Modules:grpc:ServiceTokens).");
            }

            var hasHash = !string.IsNullOrWhiteSpace(entry.TokenHash);
            var hasToken = !string.IsNullOrEmpty(entry.Token);
            if (hasHash == hasToken)
            {
                throw new InvalidOperationException(
                    $"The gRPC service token for tenant '{tenantId}' must set exactly one of TokenHash or Token.");
            }

            var digest = hasHash
                ? ParseHash(entry.TokenHash!, tenantId)
                : SHA256.HashData(Encoding.UTF8.GetBytes(entry.Token!.Trim()));

            if (bindings.Any(binding => CryptographicOperations.FixedTimeEquals(binding.TokenHash, digest)))
            {
                throw new InvalidOperationException(
                    $"The gRPC service token for tenant '{tenantId}' duplicates another configured token.");
            }

            bindings.Add(new TokenBinding(tenantId, digest));
        }

        return bindings;
    }

    private static byte[] ParseHash(string hash, string tenantId)
    {
        try
        {
            var bytes = Convert.FromHexString(hash.Trim());
            if (bytes.Length == SHA256.HashSizeInBytes)
            {
                return bytes;
            }
        }
        catch (FormatException)
        {
            // Reported below with the same message as a wrong length.
        }

        throw new InvalidOperationException(
            $"The TokenHash for tenant '{tenantId}' must be a hex-encoded SHA-256 digest (64 hex characters).");
    }

    private static RpcException Unauthenticated()
        => new(new Status(StatusCode.Unauthenticated, UnauthenticatedMessage));

    private sealed record TokenBinding(string TenantId, byte[] TokenHash);
}
