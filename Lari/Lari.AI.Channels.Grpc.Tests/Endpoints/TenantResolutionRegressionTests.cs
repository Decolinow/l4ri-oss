using Grpc.Core;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Endpoints;

/// <summary>
/// Regression: the client-supplied <c>lari-tenant-id</c> header
/// used to be the only tenant credential. It must no longer authenticate or
/// select a tenant.
/// </summary>
public sealed class TenantResolutionRegressionTests
{
    [Fact]
    public async Task HeaderOnlyRequest_IsRejectedAsUnauthenticated()
    {
        var resolver = new ServiceTokenTenantResolver(TestCallContext.Options);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { "lari-tenant-id", TestCallContext.TenantAId }
        });

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => resolver.ResolveAsync(context, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }
}
