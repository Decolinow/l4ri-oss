using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Runtime.Secrets.Recryption;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class SecretRecryptionAdminControllerTests
{
    private const string OldKey = "the-retired-encryption-key-of-enough-length-111";
    private const string NewKey = "the-current-encryption-key-of-enough-length-222";

    private static AesEncryptionService Aes(string key, string? previous = null)
        => new(new ConfigurationBuilder().AddInMemoryCollection(
            [new("LARI_ENCRYPTION_KEY", key), new("LARI_ENCRYPTION_PREVIOUS_KEYS", previous)]).Build());

    private static async Task<(SecretRecryptionAdminController Controller, InMemorySecretStore Secrets, InMemorySecurityAuditStore Audit)> CreateAsync(ISecretEncryptionService encryption)
    {
        var secrets = new InMemorySecretStore();
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        await tenants.CreateAsync(new Tenant("t1", "t1", TenantStatus.Active, true, now, now));
        var (cipher, iv) = Aes(OldKey).Encrypt("provider-key");
        await secrets.UpsertAsync(new SecretRecord("t1", "openai", cipher, iv, now, now));
        var services = new ServiceCollection()
            .AddSingleton<ISecretStore>(secrets)
            .AddSingleton<ITenantStore>(tenants)
            .AddSingleton(encryption)
            .BuildServiceProvider();
        var audit = new InMemorySecurityAuditStore();
        var controller = new SecretRecryptionAdminController(new SecretRecryptionService(services), audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "operator"), new Claim(LariClaimTypes.TenantId, "t1")], "test"))
                }
            }
        };
        return (controller, secrets, audit);
    }

    [Fact]
    public async Task StartingARunIsAcceptedAuditedAndItsProgressCanBeRead()
    {
        var current = Aes(NewKey, OldKey);
        var (controller, secrets, audit) = await CreateAsync(current);

        var accepted = Assert.IsType<AcceptedResult>(await controller.Start(new SecretRecryptionAdminController.StartRequest(), TestContext.Current.CancellationToken));
        Assert.NotNull(accepted.Value);

        // The run is in the background: wait until the stored value uses the current key.
        for (var attempt = 0; attempt < 200 && (await secrets.GetAsync("t1", "openai", TestContext.Current.CancellationToken))!.Iv.Contains(Aes(OldKey).CurrentKeyId, StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var stored = (await secrets.GetAsync("t1", "openai", TestContext.Current.CancellationToken))!;
        Assert.Equal("provider-key", Aes(NewKey).Decrypt(stored.EncryptedValue, stored.Iv));
        Assert.IsType<OkObjectResult>(controller.GetStatus());
        var entry = Assert.Single(await audit.ListAsync("t1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.SecretRecryptionStarted, entry.Action);
        Assert.Equal("operator", entry.UserId);
        Assert.DoesNotContain("provider-key", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostThatCannotNameItsKeysRefusesWithAConflict()
    {
        var (controller, _, audit) = await CreateAsync(new PlainEncryption());

        Assert.IsType<ConflictObjectResult>(await controller.Start(null, TestContext.Current.CancellationToken));
        Assert.Empty(await audit.ListAsync("t1", null, 10, TestContext.Current.CancellationToken));
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }
}
