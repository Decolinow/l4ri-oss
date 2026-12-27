using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class ExternalAuthControllerTests
{
    [Fact]
    public async Task StartRejectsUnknownProviderWithoutLookingUpTenantSettings()
    {
        var settings = new Mock<ISystemSettingsStore>(MockBehavior.Strict);
        var controller = CreateController(
            CreateConfiguration(),
            settings.Object,
            new TrackingExternalSignInCodeStore());

        var result = await controller.Start("saml", null, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundObjectResult>(result);
        settings.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StartRejectsProviderWhenCredentialsAreNotConfigured()
    {
        var settings = new Mock<ISystemSettingsStore>(MockBehavior.Strict);
        var controller = CreateController(
            CreateConfiguration(),
            settings.Object,
            new TrackingExternalSignInCodeStore());

        var result = await controller.Start("google", null, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundObjectResult>(result);
        settings.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StartRejectsProviderDisabledForTheActiveTenant()
    {
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        await tenants.CreateAsync(new Tenant(
            "default", "Default", TenantStatus.Active, true, now, now), TestContext.Current.CancellationToken);
        var settings = new Mock<ISystemSettingsStore>();
        settings.Setup(store => store.GetAsync("default", It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<LariSystemSettings>(
                LariSystemSettings.CreateDefault("default")));
        var controller = CreateController(
            CreateConfiguration(configureGoogle: true),
            settings.Object,
            new TrackingExternalSignInCodeStore(),
            tenants);

        var result = await controller.Start("google", null, TestContext.Current.CancellationToken);

        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task ExchangeRejectsBlankCodeWithoutRedeemingIt()
    {
        var codes = new TrackingExternalSignInCodeStore();
        var controller = CreateController(
            CreateConfiguration(),
            Mock.Of<ISystemSettingsStore>(),
            codes);

        var result = await controller.Exchange(
            new ExternalCodeExchangeRequest(" "),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, codes.RedemptionCalls);
    }

    [Fact]
    public async Task ExchangeHashesAndRejectsAnExpiredOrPreviouslyUsedCode()
    {
        var codes = new TrackingExternalSignInCodeStore();
        var controller = CreateController(
            CreateConfiguration(),
            Mock.Of<ISystemSettingsStore>(),
            codes);

        var result = await controller.Exchange(
            new ExternalCodeExchangeRequest("raw-one-time-code"),
            TestContext.Current.CancellationToken);

        Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(1, codes.RedemptionCalls);
        Assert.Equal(
            PasswordAuthenticationService.ExternalSignInCodeKey("raw-one-time-code"),
            codes.LastRedeemedHash);
    }

    [Fact]
    public void ExternalProviderIsConfiguredOnlyWhenBothCredentialsExist()
    {
        var partial = CreateConfiguration(configureGoogle: false, googleClientIdOnly: true);
        var complete = CreateConfiguration(configureGoogle: true);

        Assert.False(LariExternalAuthentication.IsConfigured(partial, "Google"));
        Assert.True(LariExternalAuthentication.IsConfigured(complete, "Google"));
    }

    private static ExternalAuthController CreateController(
        IConfiguration configuration,
        ISystemSettingsStore settings,
        IExternalSignInCodeStore codes,
        ITenantStore? tenants = null)
        => new(
            Mock.Of<ILariAuthenticationService>(),
            settings,
            codes,
            configuration,
            tenants,
            new InMemoryGlobalSystemSettingsStore());

    private static IConfiguration CreateConfiguration(
        bool configureGoogle = false,
        bool googleClientIdOnly = false)
    {
        var values = new Dictionary<string, string?>();
        if (configureGoogle || googleClientIdOnly)
        {
            values["Authentication:Google:ClientId"] = "client-id";
        }

        if (configureGoogle)
        {
            values["Authentication:Google:ClientSecret"] = "client-secret";
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private sealed class TrackingExternalSignInCodeStore : IExternalSignInCodeStore
    {
        public int RedemptionCalls { get; private set; }
        public string? LastRedeemedHash { get; private set; }

        public ValueTask SetAsync(
            ExternalSignInCode code,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<ExternalSignInCode?> RedeemAsync(
            string codeHash,
            CancellationToken cancellationToken = default)
        {
            RedemptionCalls++;
            LastRedeemedHash = codeHash;
            return ValueTask.FromResult<ExternalSignInCode?>(null);
        }
    }
}
