using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class AdminControllerUsageWindowTests
{
    private readonly Mock<IUsageAnalyticsService> _analytics = new(MockBehavior.Strict);

    public static TheoryData<string?, string?> WindowsOverTheLimit => new()
    {
        { "2025-01-01T00:00:00Z", "2026-03-01T00:00:00Z" },
        { "0001-01-02T00:00:00Z", "9999-12-30T00:00:00Z" },
        { "0001-01-01T00:00:00Z", null },
    };

    [Theory]
    [MemberData(nameof(WindowsOverTheLimit))]
    public async Task AWindowOverTheLongestOneIsRefusedWithoutBuildingAReport(string? since, string? until)
    {
        var result = await Controller().GetUsageAnalytics(Parse(since), Parse(until), null, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        _analytics.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("2025-01-01T00:00:00Z", "2026-02-04T23:59:59Z")]
    [InlineData(null, "0001-01-05T00:00:00Z")]
    public async Task AWindowWithinTheLimitIsBuilt(string? since, string until)
    {
        _analytics.Setup(service => service.GetReportAsync(
                "tenant-a", It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>(), It.IsAny<UsageReportSource>()))
            .ReturnsAsync((UsageAnalyticsReport)null!);

        var result = await Controller().GetUsageAnalytics(Parse(since), Parse(until), null, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
    }

    private static DateTimeOffset? Parse(string? value)
        => value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private AdminController Controller() => new(
        Mock.Of<ISystemSettingsStore>(),
        Mock.Of<IUserAccessStore>(),
        Mock.Of<IAgentRegistry>(),
        Mock.Of<IToolRegistry>(),
        Mock.Of<IBudgetStore>(),
        Mock.Of<IRagCatalogStore>(),
        Mock.Of<IIntegrationCatalogStore>(),
        Mock.Of<IChatClientProvider>(),
        Mock.Of<IModuleRegistry>(),
        new ConfigurationBuilder().Build(),
        Mock.Of<IMemoryPolicyStore>(),
        Mock.Of<IMemoryAuditStore>(),
        Mock.Of<ISecurityAuditStore>(),
        _analytics.Object,
        Mock.Of<IBudgetProgressService>(),
        Mock.Of<IModuleEnablementStore>(),
        Mock.Of<IRagPolicyStore>(),
        Mock.Of<IMemoryPolicyTemplateStore>(),
        Mock.Of<IMemoryRankingPolicyStore>(),
        Mock.Of<ISkillCatalog>())
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test"))
            }
        }
    };
}
