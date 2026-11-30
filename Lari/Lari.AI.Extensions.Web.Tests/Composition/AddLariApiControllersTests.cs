using Lari.AI.Api.Controllers;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class AddLariApiControllersTests
{
    [Fact]
    public void RegistersAllWebApiControllers()
    {
        var mvc = new ServiceCollection()
            .AddControllers()
            .AddLariApiControllers();
        var feature = new ControllerFeature();

        mvc.PartManager.PopulateFeature(feature);

        var controllers = feature.Controllers.Select(controller => controller.AsType()).ToArray();
        Assert.Contains(typeof(ModulesController), controllers);
        Assert.Contains(typeof(ModulesAdminController), controllers);
        Assert.Contains(typeof(StoragePreferencesAdminController), controllers);
        Assert.Contains(typeof(PromptsAdminController), controllers);
        Assert.Contains(typeof(PlaceholdersAdminController), controllers);
        Assert.Contains(typeof(SkillsAdminController), controllers);
        Assert.Contains(typeof(MemoryPoliciesAdminController), controllers);
        Assert.Contains(typeof(RagPoliciesAdminController), controllers);
        Assert.Contains(typeof(RagAdminController), controllers);
        Assert.Contains(typeof(EmbeddingPricingOverridesAdminController), controllers);
        Assert.Contains(typeof(BudgetsController), controllers);
        Assert.Contains(typeof(AgentsController), controllers);
        Assert.Contains(typeof(RunsController), controllers);
        Assert.Contains(typeof(SessionsController), controllers);
        Assert.Contains(typeof(ApprovalsController), controllers);
        Assert.Contains(typeof(FileUploadController), controllers);
        Assert.Contains(typeof(TenantAdminController), controllers);
        Assert.Contains(typeof(SecretsAdminController), controllers);
        Assert.Contains(typeof(ExternalAuthController), controllers);
        Assert.Contains(typeof(AuthController), controllers);
        Assert.Contains(typeof(AdminController), controllers);
        Assert.Contains(typeof(IntegrationsAdminController), controllers);
        Assert.Contains(typeof(CliApprovalsController), controllers);
        Assert.Contains(typeof(UserMemoriesController), controllers);
        Assert.Contains(typeof(PricingCatalogAdminController), controllers);
        Assert.Contains(typeof(EffectivePricingAdminController), controllers);
        Assert.Contains(typeof(PricingOverridesAdminController), controllers);
        Assert.Contains(typeof(PricingOverviewAdminController), controllers);
        Assert.Equal(40, controllers.Length);
        Assert.Contains(typeof(UsageExportAdminController), controllers);
        Assert.Contains(typeof(UsageRollupsController), controllers);
        Assert.Contains(typeof(SystemStatusController), controllers);
        Assert.Contains(typeof(AdminRunsController), controllers);
        Assert.Contains(typeof(MemoryGraphAdminController), controllers);
        Assert.Contains(typeof(MemoryEmbeddingAdminController), controllers);
        Assert.Contains(typeof(UserMemoryGraphController), controllers);
        Assert.Contains(typeof(BackgroundApprovalsController), controllers);
    }
}
