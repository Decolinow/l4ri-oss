using System.ComponentModel;
using System.Security.Claims;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SafetyGates;

/// <summary>What the same request did with a session and with a narrower token.</summary>
public sealed record CeilingReport(
    IReadOnlyList<string> SessionRan,
    IReadOnlyList<string> TokenRan,
    int TokenDenials,
    string WiderTokenRefusal,
    bool RevokedTokenAuthenticates);

/// <summary>Two synthetic tools that record that they ran.</summary>
public sealed class ReportTools
{
    /// <summary>The permission to read.</summary>
    public const string Read = "sample.reports.read";

    /// <summary>The permission to publish.</summary>
    public const string Publish = "sample.reports.publish";

    /// <summary>The tools that ran, in order.</summary>
    public List<string> Ran { get; } = [];

    /// <summary>Reads the report.</summary>
    [Description("Reads the synthetic weekly report.")]
    [LariTool("read_report", Risk = ToolRisk.ReadOnly, RequiredPermissions = [Read])]
    public string ReadReport()
    {
        Ran.Add("read_report");
        return "Sales were flat.";
    }

    /// <summary>Publishes the report.</summary>
    [Description("Publishes the synthetic weekly report.")]
    [LariTool("publish_report", Risk = ToolRisk.Write, RequiredPermissions = [Publish])]
    public string PublishReport()
    {
        Ran.Add("publish_report");
        return "Published.";
    }
}

/// <summary>A run started with a personal access token may only use what the token and its owner both allow.</summary>
public static class CeilingScenario
{
    private const string User = "ana";

    /// <summary>Runs the scenario.</summary>
    public static async Task<CeilingReport> RunAsync(SampleConsole console, CancellationToken cancellationToken)
    {
        var chat = new ScriptedChatClient();
        chat.WhenRequest(request => request.Messages.LastOrDefault()?.Role.Value == "tool"
            ? ScriptStep.Text("Done.")
            : ScriptStep.ToolCalls(("read_report", null), ("publish_report", null)));
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat });
        services.AddLariPersonalAccessTokens();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync();
        await SampleAccess.SeedUserAsync(
            provider, User, "ana@example.test", "Ana", permissions: [ReportTools.Read, ReportTools.Publish],
            cancellationToken: cancellationToken);

        var tools = new ReportTools();
        var registry = provider.GetRequiredService<InMemoryToolRegistry>();
        await registry.RegisterAsync(tools);
        var descriptors = (await registry.ListAsync(ToolQuery.All, cancellationToken))
            .Where(tool => tool.Name is "read_report" or "publish_report").ToList();
        var agent = AgentDefinitions.CreateDefault(
            name: "report-desk", description: "Works with the weekly report.", systemPrompt: "Use the tools.", tools: descriptors,
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model",
            tenantId: SampleHostDefaults.TenantId);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);

        console.Step("A personal access token is a ceiling on what a run may do");
        var tokens = provider.GetRequiredService<PersonalAccessTokenService>();
        var created = await tokens.CreateAsync(
            SampleHostDefaults.TenantId, User, "read-only script", [ReportTools.Read], TimeSpan.FromDays(1), cancellationToken);
        var wider = await tokens.CreateAsync(
            SampleHostDefaults.TenantId, User, "too wide", ["sample.reports.delete"], null, cancellationToken);
        console.Line($"A token with a permission the owner lacks: {wider.Error}");

        var (sessionRan, _) = await RunAsync(ceiling: null);
        console.Line($"Signed-in session    -> ran: {string.Join(", ", sessionRan)}");

        var token = created.Created!;
        var principal = (await tokens.AuthenticateAsync(token.Value, cancellationToken))!;
        // The claims a host puts on a request authenticated by a token; the value of the token is never printed.
        var claims = principal.Profile.Permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission))
            .Append(new Claim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken));
        var (tokenRan, denials) = await RunAsync(PermissionCeilings.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "token"))));
        console.Line($"Read-only token      -> ran: {string.Join(", ", tokenRan)}, denied calls: {denials}");

        await tokens.RevokeAsync(SampleHostDefaults.TenantId, token.Token.Id, User, mayRevokeOthers: false, cancellationToken);
        var stillWorks = await tokens.AuthenticateAsync(token.Value, cancellationToken) is not null;
        console.Line($"After revocation the token authenticates: {stillWorks}");
        return new CeilingReport(sessionRan, tokenRan, denials, wider.Error ?? string.Empty, stillWorks);

        async Task<(IReadOnlyList<string> Ran, int Denials)> RunAsync(IReadOnlyList<string>? ceiling)
        {
            tools.Ran.Clear();
            var denied = 0;
            var request = new AgentRunRequest(agent.Id, "Read the report and publish it")
            {
                TenantId = SampleHostDefaults.TenantId,
                UserId = User,
                PermissionCeiling = ceiling
            };
            await foreach (var evt in provider.GetRequiredService<IAgentRuntime>().RunAsync(request, cancellationToken))
            {
                if (evt.Type == AgentRunEventType.ToolAuthorizationDenied)
                {
                    denied++;
                }
            }

            return (tools.Ran.Order(StringComparer.Ordinal).ToList(), denied);
        }
    }
}
