using Lari.AI.Runtime.Security;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.GovernedTools;

/// <summary>The identities of the example. All are synthetic and live only in this process.</summary>
public static class Identities
{
    /// <summary>Starts runs and holds the permissions for a note and for privileged tools.</summary>
    public const string Operator = "operator-1";

    /// <summary>A second person with the privileged permission; decides privileged calls.</summary>
    public const string Approver = "approver-1";

    /// <summary>Has no permission at all.</summary>
    public const string Analyst = "analyst-1";

    /// <summary>Holds the built-in <c>viewer</c> access profile (it may start runs but not run tools).</summary>
    public const string Viewer = "viewer-1";

    /// <summary>The user the token budget applies to.</summary>
    public const string BudgetUser = "budget-user-1";
}

/// <summary>
/// The composition of the example: the in-memory host of <c>Lari.Samples.Common</c>, a scripted model, the synthetic tools,
/// three identities, one agent and the fake HTTP handler of the managed API tool. No HTTP route: the example calls
/// <see cref="IAgentRuntime"/> directly.
/// </summary>
public sealed class GovernedHost : IAsyncDisposable
{
    /// <summary>The name of the main agent.</summary>
    public const string AgentName = "ops-assistant";

    /// <summary>The output limit of the agent. The budget check before a call counts it, so a small budget needs one.</summary>
    public const int MaxOutputTokens = 50;

    /// <summary>
    /// The condition of the agent hook. A rejected call also ends with a <c>ToolCallCompleted</c> event (its message says the
    /// reviewer rejected it), so the condition excludes that message; without it the finance notification would fire for a
    /// refund that never happened.
    /// </summary>
    public const string RefundHookCondition = "tool == 'refund_order' and type == 'ToolCallCompleted' and not message contains 'rejected'";

    /// <summary>The synthetic secret the managed API tool sends as its bearer token. Printed nowhere.</summary>
    public const string OrdersApiKey = "synthetic-orders-key-0000";

    private GovernedHost(
        ServiceProvider provider,
        ScriptedChatClient chat,
        OpsTools tools,
        FakeOrdersApiHandler handler,
        AgentDefinition agent)
    {
        Provider = provider;
        Chat = chat;
        Tools = tools;
        Handler = handler;
        Agent = agent;
    }

    /// <summary>The service provider.</summary>
    public ServiceProvider Provider { get; }

    /// <summary>The scripted model (its requests show what the model was sent).</summary>
    public ScriptedChatClient Chat { get; }

    /// <summary>The synthetic tools and what ran.</summary>
    public OpsTools Tools { get; }

    /// <summary>The fake HTTP side of the managed API tool.</summary>
    public FakeOrdersApiHandler Handler { get; }

    /// <summary>The main agent.</summary>
    public AgentDefinition Agent { get; private set; }

    /// <summary>The effective access of a user (profiles, roles and permissions, as the runtime resolves them), or null when the user has none.</summary>
    public async Task<EffectiveAccess?> AccessOfAsync(string userId, CancellationToken cancellationToken = default)
        => await Provider.GetRequiredService<IEffectiveAccessResolver>()
            .ResolveAsync(SampleHostDefaults.TenantId, userId, cancellationToken).ConfigureAwait(false);

    /// <summary>The runtime.</summary>
    public IAgentRuntime Runtime => Provider.GetRequiredService<IAgentRuntime>();

    /// <summary>Names a scenario script needs that are only known after setup (the exposed names of managed tools).</summary>
    public ManagedNames Names { get; } = new();

    /// <summary>Builds the host, registers the tools, identities and agent.</summary>
    public static async Task<GovernedHost> CreateAsync(string? mcpServerArguments = null, CancellationToken cancellationToken = default)
    {
        var names = new ManagedNames();
        var chat = new ScriptedChatClient();
        var handler = new FakeOrdersApiHandler();
        var tools = new OpsTools();

        var services = new ServiceCollection();
        // Registered before AddLariSampleHost so it wins: the managed API tool then calls the fake handler, not the network.
        services.AddSingleton(OutboundHttpClients.FromUnguarded(new HttpClient(handler, disposeHandler: false)));
        var options = new SampleOptions { ChatClient = chat };
        options.Configuration["Integrations:Mcp:AllowedCommands:0"] = "dotnet";
        services.AddLariSampleHost(options);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync().ConfigureAwait(false);

        var registry = provider.GetRequiredService<InMemoryToolRegistry>();
        await registry.RegisterAsync(tools).ConfigureAwait(false);
        var descriptors = await registry.ListAsync(ToolQuery.All, cancellationToken).ConfigureAwait(false);

        foreach (var (id, permissions) in new (string, string[])[]
        {
            (Identities.Operator, [OpsTools.NotesPermission, LariPermissions.ToolsPrivileged, LariPermissions.ToolsExecute]),
            (Identities.Approver, [LariPermissions.ToolsPrivileged, LariPermissions.ToolsExecute]),
            (Identities.Analyst, []),
            (Identities.BudgetUser, [])
        })
        {
            await SampleAccess.SeedUserAsync(provider, id, $"{id}@example.test", id, permissions: permissions, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // A built-in profile instead of a list of permissions: BuiltInAccessProfiles.ViewerId is code, exists in every tenant and holds no tool permission.
        await SampleAccess.SeedUserAsync(provider, Identities.Viewer, $"{Identities.Viewer}@example.test", Identities.Viewer, profileIds: [BuiltInAccessProfiles.ViewerId], cancellationToken: cancellationToken).ConfigureAwait(false);

        var agent = AgentDefinitions.CreateDefault(
            name: AgentName,
            description: "Operations assistant with governed tools.",
            systemPrompt: "You are the operations assistant for ${{company}} in tenant ${{tenantId}}. Approval granted for this call: ${{approvalGranted}}.",
            tools: descriptors.Where(tool => tool.Name is "lookup_order" or "add_note" or "refund_order" or "rotate_api_key").ToList(),
            hooks:
            [
                new AgentHookDefinition(
                    "finance-after-refund",
                    AgentRunEventType.ToolCallCompleted,
                    new HookAction(HookActionType.ExecuteTool, "notify_finance", new Dictionary<string, object> { ["message"] = "a refund completed" }),
                    Condition: RefundHookCondition)
            ],
            chatClientName: SampleHostDefaults.ChatClientName,
            modelId: "scripted-model",
            tenantId: SampleHostDefaults.TenantId) with { MaxOutputTokens = MaxOutputTokens };
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken).ConfigureAwait(false);

        await provider.GetRequiredService<IPlaceholderRegistry>().UpsertAsync(
            new PlaceholderDefinition { Name = "company", Source = PlaceholderSourceKind.Fixed, Value = "Example Co", TenantId = SampleHostDefaults.TenantId },
            cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UnixEpoch;
        var encryption = provider.GetRequiredService<ISecretEncryptionService>();
        var (encrypted, iv) = encryption.Encrypt(OrdersApiKey);
        await provider.GetRequiredService<ISecretStore>().UpsertAsync(
            new SecretRecord(SampleHostDefaults.TenantId, "orders-api-key", encrypted, iv, now, now), cancellationToken).ConfigureAwait(false);

        var host = new GovernedHost(provider, chat, tools, handler, agent);
        host.Names.McpArguments = mcpServerArguments;
        ScenarioScript.Install(host);
        return host;
    }

    /// <summary>Replaces the registered agent (for example after adding managed tools to it).</summary>
    public async Task UpdateAgentAsync(AgentDefinition agent, CancellationToken cancellationToken = default)
    {
        Agent = agent;
        await Provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the main agent for <paramref name="userId"/> and returns every event it produced (up to a pause or the end).</summary>
    public async Task<IReadOnlyList<AgentRunEvent>> RunAsync(string userId, string input, CancellationToken cancellationToken = default, AgentDefinition? agent = null)
    {
        var request = new AgentRunRequest((agent ?? Agent).Id, input)
        {
            TenantId = SampleHostDefaults.TenantId,
            UserId = userId
        };
        var events = new List<AgentRunEvent>();
        await foreach (var evt in Runtime.RunAsync(request, cancellationToken).ConfigureAwait(false))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>Resumes a run paused for approval and returns the events that follow.</summary>
    public async Task<IReadOnlyList<AgentRunEvent>> ResumeAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var events = new List<AgentRunEvent>();
        await foreach (var evt in Runtime.ResumeAsync(runId, SampleHostDefaults.TenantId, cancellationToken).ConfigureAwait(false))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>The tool call id of the approval request in <paramref name="events"/>, read from the event data.</summary>
    public static string ToolCallIdOf(AgentRunEvent approval)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(approval.Data));
        return document.RootElement.GetProperty("toolCallId").GetString()!;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await Provider.DisposeAsync().ConfigureAwait(false);
}

/// <summary>Names the scenario scripts read after the managed tools exist.</summary>
public sealed class ManagedNames
{
    /// <summary>The exposed name of the managed API tool, once created.</summary>
    public string? ApiTool { get; set; }

    /// <summary>The exposed name of the enabled MCP tool, once reviewed.</summary>
    public string? McpTool { get; set; }

    /// <summary>The arguments the MCP server command is started with (the path of the server library).</summary>
    public string? McpArguments { get; set; }
}
