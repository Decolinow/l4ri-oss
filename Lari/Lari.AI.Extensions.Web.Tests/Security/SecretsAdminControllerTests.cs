using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class SecretsAdminControllerTests
{
    [Fact]
    public async Task ListSecretsReturnsOnlyKeysFromCurrentTenant()
    {
        var store = new InMemorySecretStore();
        await store.UpsertAsync(CreateSecret("tenant-a", "sample-secret", "encrypted-a"), TestContext.Current.CancellationToken);
        await store.UpsertAsync(CreateSecret("tenant-b", "billing", "encrypted-b"), TestContext.Current.CancellationToken);
        var controller = CreateController(store, new RecordingEncryptionService(), "tenant-a");

        var result = Assert.IsType<OkObjectResult>(
            await controller.ListSecrets(TestContext.Current.CancellationToken));

        Assert.Equal(new[] { "sample-secret" }, Assert.IsAssignableFrom<IEnumerable<string>>(result.Value));
    }

    [Fact]
    public async Task SetSecretRejectsMissingKeyOrValueWithoutEncryptingOrPersisting()
    {
        var store = new InMemorySecretStore();
        var encryption = new RecordingEncryptionService();
        var controller = CreateController(store, encryption, "tenant-a");

        Assert.IsType<BadRequestObjectResult>(await controller.SetSecret(
            new SetSecretRequest { Key = " ", Value = "secret" },
            TestContext.Current.CancellationToken));
        Assert.IsType<BadRequestObjectResult>(await controller.SetSecret(
            new SetSecretRequest { Key = "sample-secret", Value = " " },
            TestContext.Current.CancellationToken));

        Assert.Equal(0, encryption.EncryptionCalls);
        Assert.Empty(await store.ListAsync("tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetSecretEncryptsValueAndPersistsItUnderCurrentTenant()
    {
        var store = new InMemorySecretStore();
        var encryption = new RecordingEncryptionService();
        var controller = CreateController(store, encryption, "tenant-a");
        var before = DateTimeOffset.UtcNow;

        var result = await controller.SetSecret(
            new SetSecretRequest { Key = "sample-secret", Value = "clear-text-token" },
            TestContext.Current.CancellationToken);

        var persisted = await store.GetAsync("tenant-a", "sample-secret", TestContext.Current.CancellationToken);
        var after = DateTimeOffset.UtcNow;

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(1, encryption.EncryptionCalls);
        Assert.Equal("encrypted:clear-text-token", persisted?.EncryptedValue);
        Assert.Equal("test-iv", persisted?.Iv);
        Assert.NotEqual("clear-text-token", persisted?.EncryptedValue);
        Assert.InRange(persisted!.CreatedAt, before, after);
        Assert.InRange(persisted.UpdatedAt, before, after);
    }

    [Fact]
    public async Task DeleteSecretIsTenantScopedAndReturnsNotFoundWhenAbsent()
    {
        var store = new InMemorySecretStore();
        await store.UpsertAsync(CreateSecret("tenant-a", "shared-name", "encrypted-a"), TestContext.Current.CancellationToken);
        await store.UpsertAsync(CreateSecret("tenant-b", "shared-name", "encrypted-b"), TestContext.Current.CancellationToken);
        var controller = CreateController(store, new RecordingEncryptionService(), "tenant-a");

        Assert.IsType<NoContentResult>(await controller.DeleteSecret(
            "shared-name",
            TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync("tenant-a", "shared-name", TestContext.Current.CancellationToken));
        Assert.Equal("encrypted-b", (await store.GetAsync("tenant-b", "shared-name", TestContext.Current.CancellationToken))?.EncryptedValue);
        Assert.IsType<NotFoundResult>(await controller.DeleteSecret(
            "shared-name",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrincipalWithoutTenantClaimUsesTheDefaultTenant()
    {
        var store = new InMemorySecretStore();
        await store.UpsertAsync(CreateSecret("default", "default-secret", "encrypted"), TestContext.Current.CancellationToken);
        await store.UpsertAsync(CreateSecret("", "empty-tenant-secret", "encrypted"), TestContext.Current.CancellationToken);
        var controller = CreateController(store, new RecordingEncryptionService(), tenantId: null);

        var result = Assert.IsType<OkObjectResult>(
            await controller.ListSecrets(TestContext.Current.CancellationToken));

        Assert.Equal(new[] { "default-secret" }, Assert.IsAssignableFrom<IEnumerable<string>>(result.Value));
    }

    private static SecretsAdminController CreateController(
        ISecretStore store,
        ISecretEncryptionService encryption,
        string? tenantId)
    {
        var controller = new SecretsAdminController(store, encryption);
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            tenantId is null ? [] : [new Claim(LariClaimTypes.TenantId, tenantId)],
            authenticationType: "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private static SecretRecord CreateSecret(
        string tenantId,
        string key,
        string encryptedValue)
        => new(
            tenantId,
            key,
            encryptedValue,
            "test-iv",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

    private sealed class RecordingEncryptionService : ISecretEncryptionService
    {
        public int EncryptionCalls { get; private set; }

        public (string EncryptedValue, string Iv) Encrypt(string plainText)
        {
            EncryptionCalls++;
            return ($"encrypted:{plainText}", "test-iv");
        }

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }
}
