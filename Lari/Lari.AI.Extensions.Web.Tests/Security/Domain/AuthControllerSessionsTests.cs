using System.Net;
using Xunit;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

public sealed class AuthControllerSessionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AuthenticationSession Session(string hash, string user)
        => new(hash, user, "teste", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

    [Fact]
    public async Task ListsOnlyTheSessionsOfTheUserAndKeepsWhatWasSeen()
    {
        IAuthenticationSessionStore store = new InMemoryAuthenticationSessionStore();
        await store.SetAsync(Session("a", "ana"), Ct);
        await store.SetAsync(Session("b", "bia"), Ct);
        await store.DescribeAsync("a", "Firefox", "10.1.x.x", DateTimeOffset.UtcNow, Ct);
        await store.TouchAsync("a", DateTimeOffset.UtcNow.AddHours(2), Ct);

        var session = Assert.Single((await store.ListForUserTenantAsync("ana", "teste", Ct))!);

        Assert.Equal("Firefox", session.UserAgent);
        Assert.Equal("10.1.x.x", session.Network);
    }

    [Fact]
    public void NeitherTheHashNorTheFullAddressIsShown()
    {
        Assert.DoesNotContain("secret-hash", SessionClients.PublicId("secret-hash"), StringComparison.Ordinal);
        Assert.Equal("189.12.x.x", SessionClients.Network(IPAddress.Parse("189.12.34.56")));
        Assert.Equal("2001:db8::", SessionClients.Network(IPAddress.Parse("2001:db8:1:2:3:4:5:6")));
    }
}
