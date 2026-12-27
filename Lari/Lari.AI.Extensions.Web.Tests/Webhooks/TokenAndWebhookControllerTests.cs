using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Lari.AI.Runtime.Webhooks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Extensions.Web.Tests.Webhooks;

/// <summary>The HTTP contract of the token and webhook endpoints: status codes, the one-time secret and the tenant scope.</summary>
public sealed class TokenAndWebhookControllerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static T Wire<T>(T controller, string tenant, string user) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(LariClaimTypes.TenantId, tenant), new Claim(ClaimTypes.NameIdentifier, user)], "LariBearer"))
            }
        };
        return controller;
    }

    private static PersonalAccessTokenService Tokens()
    {
        var access = new Mock<IEffectiveAccessResolver>();
        access.Setup(a => a.ResolveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string t, string u, CancellationToken _) => ValueTask.FromResult<EffectiveAccess?>(
                new EffectiveAccess(u, t, "a@example.test", "A", "a", [], [], [], [LariPermissions.RunsExecute])));
        return new PersonalAccessTokenService(new InMemoryPersonalAccessTokenStore(), access.Object);
    }

    [Fact]
    public async Task ATokenIsCreatedWithItsValueOnce_ListedWithoutIt_AndRevokedByItsOwnerOnly()
    {
        var tokens = Tokens();
        var mine = Wire(new PersonalAccessTokensController(tokens), "t", "u1");

        var created = Assert.IsType<CreatedResult>(await mine.Create(new CreatePersonalTokenRequest("ci", [LariPermissions.RunsExecute], 7), Ct));
        var body = Assert.IsType<PersonalTokenCreatedView>(created.Value);
        Assert.Equal("no-store", mine.Response.Headers.CacheControl.ToString());
        var list = Assert.IsAssignableFrom<IEnumerable<PersonalTokenView>>(Assert.IsType<OkObjectResult>(await mine.List(Ct)).Value).ToList();
        Assert.Equal(body.Token.Id, Assert.Single(list).Id);
        Assert.DoesNotContain(body.Value, System.Text.Json.JsonSerializer.Serialize(list), StringComparison.Ordinal);

        Assert.IsType<BadRequestObjectResult>(await mine.Create(new CreatePersonalTokenRequest("x", [LariPermissions.BillingManage], null), Ct));
        var other = Wire(new PersonalAccessTokensController(tokens), "t", "u2");
        Assert.IsType<NotFoundResult>(await other.Revoke(body.Token.Id, Ct));
        Assert.IsType<NoContentResult>(await mine.Revoke(body.Token.Id, Ct));
        Assert.IsType<NotFoundResult>(await mine.Revoke(body.Token.Id, Ct));

        var admin = Wire(new PersonalAccessTokensAdminController(tokens), "t", "admin");
        Assert.False(Assert.IsAssignableFrom<IEnumerable<PersonalTokenView>>(Assert.IsType<OkObjectResult>(await admin.List(Ct)).Value).Single().Active);
    }

    [Fact]
    public async Task AWebhookIsCreatedWithItsSecretOnce_ScopedToItsTenant_AndItsDeliveriesCanBeResent()
    {
        var store = new InMemoryWebhookStore();
        var service = new WebhookService(
            store, new Reversing(), new WebhookEndpointValidator(resolver: (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") })));
        var controller = Wire(new WebhooksAdminController(service), "t", "admin");

        var created = Assert.IsType<CreatedResult>(await controller.Create(new CreateWebhookRequest("https://hooks.example.test/in", ["run.*"]), Ct));
        var body = Assert.IsType<WebhookSecretView>(created.Value);
        Assert.StartsWith(WebhookService.SecretPrefix, body.Secret, StringComparison.Ordinal);
        Assert.DoesNotContain(body.Secret, System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.Get(body.Webhook.Id, Ct)).Value), StringComparison.Ordinal);
        Assert.IsType<BadRequestObjectResult>(await controller.Create(new CreateWebhookRequest("http://hooks.example.test/in", ["run.*"]), Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.Create(new CreateWebhookRequest("https://10.0.0.1/in", ["run.*"]), Ct));

        var otherTenant = Wire(new WebhooksAdminController(service), "other", "admin");
        Assert.IsType<NotFoundResult>(await otherTenant.Get(body.Webhook.Id, Ct));
        Assert.IsType<NotFoundResult>(await otherTenant.Delete(body.Webhook.Id, Ct));

        var test = Assert.IsType<AcceptedResult>(await controller.Test(body.Webhook.Id, Ct));
        var deliveries = Assert.IsAssignableFrom<IEnumerable<WebhookDeliveryView>>(Assert.IsType<OkObjectResult>(await controller.ListDeliveries(null, "pending", 50, Ct)).Value).ToList();
        var first = Assert.Single(deliveries);
        Assert.Null(first.Payload);
        var detail = Assert.IsType<WebhookDeliveryView>(Assert.IsType<OkObjectResult>(await controller.GetDelivery(first.Id, Ct)).Value);
        Assert.Contains("webhook.test", detail.Payload, StringComparison.Ordinal);
        Assert.IsType<BadRequestObjectResult>(await controller.ListDeliveries(null, "bogus", 50, Ct));
        Assert.IsType<AcceptedResult>(await controller.Resend(first.Id, Ct));
        Assert.NotNull(test.Value);

        var rotated = Assert.IsType<WebhookSecretView>(Assert.IsType<OkObjectResult>(await controller.RotateSecret(body.Webhook.Id, Ct)).Value);
        Assert.NotEqual(body.Secret, rotated.Secret);
        Assert.IsType<NoContentResult>(await controller.Delete(body.Webhook.Id, Ct));
    }

    private sealed class Reversing : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (new string(plainText.Reverse().ToArray()), "iv");

        public string Decrypt(string encryptedValue, string iv) => new(encryptedValue.Reverse().ToArray());
    }
}
