using Lari.AI.Api.Security;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class HomeControllerTests
{
    private const string Token = "long-lived-token-0123456789-a1b2";

    private readonly Mock<IHomeConnectionStore> _connections = new();
    private readonly Mock<IHomeEntityGrantStore> _grants = new();
    private readonly Mock<IHomeLimitsStore> _limits = new();
    private readonly Mock<IHomeAuditStore> _history = new();
    private readonly Mock<IHomeAutomationClient> _client = new();
    private readonly Mock<ISecretEncryptionService> _encryption = new();
    private readonly Mock<IHomeProfileDirectory> _people = new();
    private HomeConnection? _saved;

    public HomeControllerTests()
    {
        _encryption.Setup(e => e.Encrypt(It.IsAny<string>())).Returns(("cipher", "iv"));
        _connections.Setup(s => s.GetAsync("tenant-1", It.IsAny<CancellationToken>())).Returns(() => ValueTask.FromResult(_saved));
        _connections.Setup(s => s.UpsertAsync(It.IsAny<HomeConnection>(), It.IsAny<CancellationToken>()))
            .Callback<HomeConnection, CancellationToken>((connection, _) => _saved = connection)
            .Returns(ValueTask.CompletedTask);
        _grants.Setup(s => s.GetGrantsAsync("tenant-1", It.IsAny<HomeGrantSubject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlySet<string>)new HashSet<string>());
        _client.Setup(c => c.ListEntitiesAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<HomeEntity>)[new HomeEntity("light.kitchen", "Kitchen", "off")]);
        _history.Setup(h => h.QueryAsync(It.IsAny<string>(), It.IsAny<HomeAuditFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HomeAuditPage([], null));
    }

    [Fact]
    public async Task TheListOfAPersonWithoutAHouseProfileIsSaidToBeIgnored()
    {
        _people.Setup(p => p.ProfileOfAsync("tenant-1", "u1", It.IsAny<CancellationToken>())).ReturnsAsync(HomeProfile.Guest);

        var result = await Controller(LariPermissions.IntegrationsManage).GetUserGrants("u1", TestContext.Current.CancellationToken);

        Assert.True(Assert.IsType<HomeGrantsBody>(Assert.IsType<OkObjectResult>(result).Value).Ignored);
    }

    [Fact]
    public void APersonalTokenCannotChangeTheHome()
    {
        var changes = typeof(HomeController).GetMethods()
            .Where(method => method.GetCustomAttributes(true).Any(a => a is HttpPutAttribute or HttpPostAttribute or HttpDeleteAttribute));

        Assert.All(changes, method => Assert.NotEmpty(method.GetCustomAttributes(typeof(DenyPersonalTokenAttribute), false)));
    }

    [Fact]
    public async Task TheConnectionSaysWhatTheNetworkRuleAllows()
    {
        var controller = Controller(
            new HomeOptions { NetworkAllowedAddress = "192.168.0.20:8123" }, null, LariPermissions.IntegrationsManage);

        var read = await controller.GetConnection(TestContext.Current.CancellationToken);

        var view = Assert.IsType<HomeConnectionView>(Assert.IsType<OkObjectResult>(read).Value);
        Assert.Equal("192.168.0.20:8123", view.NetworkAllows);
    }

    [Fact]
    public async Task SavedTokenIsEncryptedAndNeverReturned()
    {
        var controller = Controller(LariPermissions.IntegrationsManage);

        var saved = await controller.SaveConnection(new("http://192.168.0.20:8123", Token), TestContext.Current.CancellationToken);
        var read = await controller.GetConnection(TestContext.Current.CancellationToken);

        Assert.Equal("cipher", _saved!.Token.CipherText);
        Assert.Equal("a1b2", _saved.TokenHint);
        foreach (var result in new[] { saved, read })
        {
            var json = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result).Value);
            Assert.DoesNotContain(Token, json, StringComparison.Ordinal);
            Assert.DoesNotContain("cipher", json, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("http://203.0.113.5:8123")]
    [InlineData("http://93.184.216.34:8123")]
    [InlineData("https://169.254.169.254")]
    [InlineData("http://127.0.0.1:8123")]
    [InlineData("ftp://192.168.0.20")]
    [InlineData("http://user:pass@192.168.0.20:8123")]
    [InlineData("http://192.168.0.20:8123/api")]
    [InlineData("http://metadata.example:8123")]
    public async Task UnsafeAddressIsRefused(string address)
    {
        var result = await Controller(LariPermissions.IntegrationsManage)
            .SaveConnection(new(address, Token), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(_saved);
    }

    [Theory]
    [InlineData("http://10.43.0.1:8123")]
    [InlineData("http://10.42.0.7:8123")]
    [InlineData("http://mongodb.lari.svc.cluster.local:8123")]
    public async Task AddressOfTheClusterIsRefused(string address)
    {
        var controller = Controller(Cluster(), "10.43.21.125", LariPermissions.IntegrationsManage);

        var result = await controller.SaveConnection(new(address, Token), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(_saved);
    }

    [Theory]
    [InlineData("http://home-assistant.lari-home.svc.cluster.local:8123")]
    [InlineData("http://192.168.0.20:8123")]
    [InlineData("http://10.0.0.20:8123")]
    public async Task ListedDemoAndHomeNetworkAreAccepted(string address)
    {
        var controller = Controller(Cluster(), "10.43.21.125", LariPermissions.IntegrationsManage);

        var result = await controller.SaveConnection(new(address, Token), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task UnresolvedLocalNameAsksForTheIpAddress()
    {
        var controller = Controller(new HomeOptions(), null, LariPermissions.IntegrationsManage);

        var result = await controller.SaveConnection(new("http://homeassistant.local:8123", Token), TestContext.Current.CancellationToken);

        var body = JsonSerializer.Serialize(Assert.IsType<BadRequestObjectResult>(result).Value);
        Assert.Contains("IP address", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavedTokenDoesNotFollowANewAddress()
    {
        var controller = Controller(LariPermissions.IntegrationsManage);
        await controller.SaveConnection(new("http://192.168.0.20:8123", Token), TestContext.Current.CancellationToken);

        var result = await controller.SaveConnection(new("http://192.168.0.99:8123"), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("192.168.0.20", _saved!.BaseUrl.Host);
    }

    [Fact]
    public async Task TestReportsAnOldVersion()
    {
        var controller = Controller(LariPermissions.IntegrationsManage);
        await controller.SaveConnection(new("http://192.168.0.20:8123", Token), TestContext.Current.CancellationToken);
        _client.Setup(c => c.ProbeAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HomeConnectionProbe(HomeConnectionStatus.Connected) { Version = "2026.11.3" });

        var result = await controller.Test(TestContext.Current.CancellationToken);

        Assert.True(Assert.IsType<HomeTestView>(Assert.IsType<OkObjectResult>(result).Value).UpdateRecommended);
    }

    [Fact]
    public async Task OnlyKnownEntitiesCanBeGranted()
    {
        var controller = Controller(LariPermissions.IntegrationsManage);

        var unknown = await controller.SaveUserGrants("user-2", new(["lock.front"]), TestContext.Current.CancellationToken);
        var known = await controller.SaveUserGrants("user-2", new(["light.kitchen"]), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(unknown);
        Assert.IsType<OkObjectResult>(known);
        _grants.Verify(
            s => s.SetGrantsAsync("tenant-1", It.IsAny<HomeGrantSubject>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LimitsOutOfRangeAreRefused()
    {
        var result = await Controller(LariPermissions.IntegrationsManage)
            .SaveLimits(new(121, 2, 5, 4, 200), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task HistoryOfAUserWithoutThePermissionIsOnlyTheirOwn()
    {
        await Controller().History(userId: "somebody-else", cancellationToken: TestContext.Current.CancellationToken);

        _history.Verify(h => h.QueryAsync("tenant-1", It.Is<HomeAuditFilter>(f => f.UserId == "user-1"), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task HistorySaysWhatBecameOfEachConfirmation()
    {
        var now = DateTimeOffset.UtcNow;
        var actor = HomeActor.ForUser("tenant-1", "user-1", HomeProfile.Adult, HomeChannel.Console);
        HomeAuditEntry Entry(string entity, DateTimeOffset at, HomeAuditResult result, string? detail = null, string? approval = null)
            => new(Guid.NewGuid(), at, actor, entity, "lock", HomeRiskClass.Medium, result) { Detail = detail, ApprovalId = approval };
        HomeAuditEntry[] entries =
        [
            Entry("lock.a", now.AddHours(-1).AddSeconds(5), HomeAuditResult.Succeeded, approval: "confirmation:run-2"),
            Entry("lock.a", now.AddHours(-1), HomeAuditResult.Pending, "confirmation"),
            Entry("lock.b", now.AddHours(-1), HomeAuditResult.Pending, "confirmation"),
            Entry("lock.c", now, HomeAuditResult.Pending, "confirmation")
        ];
        _history.Setup(h => h.QueryAsync("tenant-1", It.IsAny<HomeAuditFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HomeAuditPage(entries, null));

        var result = await Controller().History(cancellationToken: TestContext.Current.CancellationToken);

        var items = Assert.IsType<HomeHistoryView>(Assert.IsType<OkObjectResult>(result).Value).Items;
        Assert.Equal([null, "confirmation_confirmed", "confirmation_expired", "confirmation"], items.Select(item => item.Detail));
    }

    // Every host name resolves to the cloud metadata address, so only literal addresses can be accepted.
    private HomeController Controller(params string[] permissions) => Controller(new HomeOptions(), "169.254.169.254", permissions);

    private static HomeOptions Cluster() => new()
    {
        BlockedNetworks = ["10.42.0.0/16", "10.43.0.0/16"],
        AllowedClusterHosts = ["home-assistant.lari-home.svc.cluster.local"]
    };

    private HomeController Controller(HomeOptions options, string? resolved, params string[] permissions)
        => new(
            _connections.Object, _grants.Object, _limits.Object, _history.Object, _client.Object, _encryption.Object,
            Microsoft.Extensions.Options.Options.Create(options),
            resolver: (_, _) => Task.FromResult(resolved is null ? [] : new[] { IPAddress.Parse(resolved) }),
            people: _people.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(LariClaimTypes.TenantId, "tenant-1"),
                        new Claim(ClaimTypes.NameIdentifier, "user-1"),
                        .. permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission))
                    ], "test"))
                }
            }
        };
}
