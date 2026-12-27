using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>The sign-in limit per identifier holds from any address and leaves other identifiers alone.</summary>
public sealed class CoreApiLoginIdentifierLimitTests
{
    private const string AddressHeader = "X-Test-Address";

    // TestServer has no peer address: the test names one per request.
    private sealed class AddressFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use((context, proceed) =>
                {
                    if (IPAddress.TryParse(context.Request.Headers[AddressHeader].ToString(), out var address))
                    {
                        context.Connection.RemoteIpAddress = address;
                    }

                    return proceed(context);
                });
                next(app);
            };
    }

    [Fact]
    public async Task TheEleventhSignInOfAnIdentifier_Is429FromAnyAddress_AndAnotherIdentifierPasses()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddSingleton<IStartupFilter, AddressFromHeader>()
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var allowed = await SignInAsync(tenant, attempt % 2 == 0 ? "Victim@Example.test" : " victim@example.test ", $"10.0.0.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        }

        using var refused = await SignInAsync(tenant, "victim@example.test", "10.0.0.11");
        using var other = await SignInAsync(tenant, "someone-else@example.test", "10.0.0.11");

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
    }

    private static Task<HttpResponseMessage> SignInAsync(CoreApiTestTenant tenant, string identifier, string address)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { tenantId = tenant.TenantId, identifier, password = "wrong" })
        };
        request.Headers.Add(AddressHeader, address);
        return tenant.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
