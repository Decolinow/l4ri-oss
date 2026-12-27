using System.Reflection;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Security;

public sealed class LariPermissionsBoundaryTests
{
    [Fact]
    public void PublicPermissionIdentifiersContainOnlyCoreCapabilities()
    {
        var actual = typeof(LariPermissions)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(field => field.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "AgentsManage",
                "AuditRead",
                "BillingManage",
                "ChannelsManage",
                "ChannelsSimulate",
                "IntegrationsManage",
                "KnowledgeManage",
                "MediaManageAll",
                "MemoriesManageAll",
                "MemoriesReadAll",
                "PlansApprove",
                "PlansManage",
                "PlansRead",
                "PlansSettings",
                "PlatformView",
                "ProfilesManage",
                "RunsExecute",
                "RunsFork",
                "RunsManageAll",
                "RunsReadAll",
                "SecretsManage",
                "StatusView",
                "SystemConfigure",
                "TenantsManage",
                "ToolsExecute",
                "ToolsFilesManage",
                "ToolsFilesWrite",
                "ToolsPrivileged",
                "UsageRead"
            },
            actual);
    }
}
