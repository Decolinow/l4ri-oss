using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Endpoints;

public sealed class ServiceTokenTenantResolverTests
{
    private const string AuthorizationKey = "authorization";

    [Fact]
    public async Task ValidToken_ResolvesBoundTenant()
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);

        var tenantId = await resolver.ResolveAsync(
            TestCallContext.Create(TestCallContext.TenantBId), TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(TestCallContext.TenantBId, tenantId);
    }

    [Fact]
    public async Task ValidTokenHash_ResolvesBoundTenant()
    {
        var options = new GrpcChannelOptions
        {
            Enabled = true,
            ServiceTokens =
            [
                new GrpcServiceTokenOptions
                {
                    TenantId = TestCallContext.TenantAId,
                    TokenHash = Sha256Hex("hashed-token-a"),
                },
            ],
        };
        var resolver = new ServiceTokenTenantResolver(options);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { AuthorizationKey, "Bearer hashed-token-a" }
        });

        var tenantId = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(TestCallContext.TenantAId, tenantId);
    }

    [Fact]
    public async Task BearerSchemeIsCaseInsensitive()
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { AuthorizationKey, $"bearer {TestCallContext.TokenFor(TestCallContext.TenantAId)}" }
        });

        var tenantId = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(TestCallContext.TenantAId, tenantId);
    }

    [Fact]
    public async Task TenantHeaderCannotOverrideTokenTenant()
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { AuthorizationKey, $"Bearer {TestCallContext.TokenFor(TestCallContext.TenantAId)}" },
            { "lari-tenant-id", TestCallContext.TenantBId }
        });

        var tenantId = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(TestCallContext.TenantAId, tenantId);
    }

    [Fact]
    public async Task MissingAuthorization_ReturnsUnauthenticated()
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => resolver.ResolveAsync(TestCallContext.WithoutCredentials(), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Theory]
    [InlineData("Bearer wrong-token")]
    [InlineData("Bearer ")]
    [InlineData("Basic dGVzdDp0ZXN0")]
    [InlineData("")]
    public async Task WrongOrMalformedCredentials_ReturnsUnauthenticated(string authorization)
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { AuthorizationKey, authorization }
        });

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => resolver.ResolveAsync(context, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public void EnabledWithoutServiceTokens_RefusesToStart()
    {
        var options = new GrpcChannelOptions { Enabled = true };

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceTokenTenantResolver(options));

        Assert.Contains("no service tokens are configured", exception.Message);
    }

    [Fact]
    public void DisabledWithoutServiceTokens_IsConstructible()
    {
        var resolver = new ServiceTokenTenantResolver(new GrpcChannelOptions { Enabled = false });

        Assert.NotNull(resolver);
    }

    private static string Sha256Hex(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
