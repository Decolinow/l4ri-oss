using Grpc.Core;
using Grpc.Core.Testing;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Endpoints;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Infrastructure;

internal static class TestCallContext
{
    public const string TenantAId = "tenant-a";
    public const string TenantBId = "tenant-b";

    /// <summary>
    /// Channel options with an enabled channel and one service token per test
    /// tenant. Raw tokens are used here only; production config uses TokenHash.
    /// </summary>
    public static GrpcChannelOptions Options { get; } = new()
    {
        Enabled = true,
        ServiceTokens =
        [
            new GrpcServiceTokenOptions { TenantId = TenantAId, Token = TokenFor(TenantAId) },
            new GrpcServiceTokenOptions { TenantId = TenantBId, Token = TokenFor(TenantBId) },
        ],
    };

    public static string TokenFor(string tenantId) => $"test-service-token-{tenantId}";

    /// <summary>A call authenticated with the service token of <paramref name="tenantId"/>.</summary>
    public static ServerCallContext Create(string tenantId)
        => WithHeaders(new Metadata
        {
            { ServiceTokenTenantResolver.AuthorizationHeaderName, $"Bearer {TokenFor(tenantId)}" }
        });

    /// <summary>A call that presents no credentials at all.</summary>
    public static ServerCallContext WithoutCredentials()
        => WithHeaders(new Metadata());

    public static ServerCallContext WithHeaders(Metadata headers)
        => TestServerCallContext.Create(
            "/lari.channels.grpc.v1.GrpcChannel/Execute",
            "localhost",
            DateTime.UtcNow.AddSeconds(30),
            headers,
            TestContext.Current.CancellationToken,
            "peer",
            null,
            null,
            _ => Task.CompletedTask,
            () => WriteOptions.Default,
            _ => { });
}
