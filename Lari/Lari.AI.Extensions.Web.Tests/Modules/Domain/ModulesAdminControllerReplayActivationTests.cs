using Lari.AI.Api.Controllers;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>POST api/admin/modules/{name}/replay-activation.</summary>
public sealed class ModulesAdminControllerReplayActivationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ModulesAdminController Controller, Mock<IModuleActivationService> Activation)> CreateAsync(bool? enabled)
    {
        var enablement = new InMemoryModuleEnablementStore();
        if (enabled is { } value)
        {
            await enablement.UpsertAsync(
                new ModuleEnablementRecord("default", "crm", value, DateTimeOffset.UtcNow, "system"), cancellationToken: Ct);
        }

        var activation = new Mock<IModuleActivationService>();
        var controller = new ModulesAdminController(
            new InMemoryModuleRegistry([new ModuleDescriptor("crm", ModuleCategory.Social, "CRM")]),
            enablement,
            new ConfigurationBuilder().Build(),
            activationService: activation.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, activation);
    }

    [Fact]
    public async Task ReplayActivation_OfAnEnabledModule_RunsTheHandlersAgain()
    {
        var (controller, activation) = await CreateAsync(enabled: true);

        Assert.IsType<OkObjectResult>(await controller.ReplayActivation("CRM", Ct));

        activation.Verify(service => service.ReplayActivationAsync("default", "crm", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task ReplayActivation_OfAModuleThatIsNotEnabled_IsAConflict(bool? enabled)
    {
        var (controller, activation) = await CreateAsync(enabled);

        Assert.IsType<ConflictObjectResult>(await controller.ReplayActivation("crm", Ct));

        activation.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReplayActivation_OfAnUnknownModule_IsNotFound()
    {
        var (controller, _) = await CreateAsync(enabled: true);

        Assert.IsType<NotFoundObjectResult>(await controller.ReplayActivation("nope", Ct));
    }
}
