using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class WhatsAppSettingsControllerTests
{
    [Fact]
    public void ConfiguringTheChannel_NeedsItsOwnPermission()
        => Assert.Equal(
            LariPermissions.ChannelsManage,
            typeof(WhatsAppSettingsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);

    [Fact]
    public async Task ASecretIsNamedNeverReturned_AndTheChangeIsAudited()
    {
        var token = TestContext.Current.CancellationToken;
        var audit = new InMemorySecurityAuditStore();
        var controller = Create(Service(), audit, LariPermissions.ChannelsManage, LariPermissions.SecretsManage);

        var result = Assert.IsType<OkObjectResult>(await controller.Save(Request("simulator", "wa-token"), token));

        var json = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain("cipher", json);
        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, token));
        Assert.Equal(SecurityAuditAction.WhatsAppSettingsChanged, entry.Action);
        Assert.DoesNotContain("wa-token", entry.Detail);
    }

    [Fact]
    public async Task ChoosingASecretWithoutTheSecretsPermission_Is403()
    {
        var controller = Create(Service(), new InMemorySecurityAuditStore(), LariPermissions.ChannelsManage);

        var result = await controller.Save(Request("simulator", "wa-token"), TestContext.Current.CancellationToken);

        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("nope", "wa-token")]
    [InlineData("simulator", "missing")]
    [InlineData("meta", "wa-token")]
    public async Task AnInvalidOrIncompleteConfiguration_Is400(string mode, string secretKey)
    {
        var controller = Create(
            Service(), new InMemorySecurityAuditStore(), LariPermissions.ChannelsManage, LariPermissions.SecretsManage);

        var result = await controller.Save(Request(mode, secretKey), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task WithoutTheChannelRegistered_Is404()
    {
        var controller = Create(null, new InMemorySecurityAuditStore(), LariPermissions.ChannelsManage);

        Assert.IsType<NotFoundResult>(await controller.Get(TestContext.Current.CancellationToken));
    }

    private static SaveWhatsAppSettingsRequest Request(string mode, string accessTokenKey)
        => new(mode, "111", null, "v27.0", null, accessTokenKey, null, null);

    private static IWhatsAppSettingsService Service()
    {
        var saved = new WhatsAppTenantSettings { TenantId = "tenant-1" };
        var service = new Mock<IWhatsAppSettingsService>();
        service.Setup(value => value.GetAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EffectiveWhatsAppSettings(saved, false, false, false, false));
        service.Setup(value => value.DescribeAsync(It.IsAny<WhatsAppTenantSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WhatsAppTenantSettings settings, CancellationToken _) => new(settings, false, true, false, false));
        service.Setup(value => value.TrySaveAsync(It.IsAny<WhatsAppTenantSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WhatsAppTenantSettings settings, CancellationToken _) =>
            {
                saved = settings;
                return true;
            });
        return service.Object;
    }

    private static WhatsAppSettingsController Create(
        IWhatsAppSettingsService? service, InMemorySecurityAuditStore audit, params string[] permissions)
    {
        var secrets = new Mock<ISecretStore>();
        secrets.Setup(value => value.GetAsync("tenant-1", "wa-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SecretRecord("tenant-1", "wa-token", "cipher", "iv", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        return new WhatsAppSettingsController(secrets.Object, service, audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(LariClaimTypes.TenantId, "tenant-1"),
                        new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                        .. permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission))
                    ], "test"))
                }
            }
        };
    }
}
