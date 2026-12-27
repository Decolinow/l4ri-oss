using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Hosting;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.AgentTeam;

/// <summary>Identities of the example.</summary>
public static class TeamUsers
{
    /// <summary>Holds the Operator profile, whose role the billing agent requires.</summary>
    public const string Staff = "staff-1";

    /// <summary>Holds no profile with that role, so the billing agent is not available to this user.</summary>
    public const string Visitor = "visitor-1";

    /// <summary>The role the billing agent requires: the name of the built-in Operator profile (roles are the names of built-in profiles).</summary>
    public const string BillingRole = LariRoles.Operator;
}

/// <summary>
/// The composition of the example: the in-memory host of <c>Lari.Samples.Common</c>, the built-in orchestrator, three
/// specialists, the skill and prompt catalogs loaded from <c>data/</c>, a scripted model and two identities.
/// </summary>
public sealed class TeamHost : IAsyncDisposable
{
    private TeamHost(ServiceProvider provider, ScriptedChatClient chat, ToolSnapshotChatClient snapshots, TeamTools tools, string dataDirectory)
    {
        Provider = provider;
        Chat = chat;
        Snapshots = snapshots;
        Tools = tools;
        DataDirectory = dataDirectory;
    }

    /// <summary>The model id the agents carry.</summary>
    public string ModelId { get; private init; } = "scripted-model";

    /// <summary>The service provider.</summary>
    public ServiceProvider Provider { get; }

    /// <summary>The scripted model; its requests show what each agent was sent and offered.</summary>
    public ScriptedChatClient Chat { get; }

    /// <summary>The tools offered on each model call, as they were at the time of the call.</summary>
    public ToolSnapshotChatClient Snapshots { get; }

    /// <summary>The synthetic tools and what ran.</summary>
    public TeamTools Tools { get; }

    /// <summary>The folder the skills and prompts were loaded from.</summary>
    public string DataDirectory { get; }

    /// <summary>The agents the example registered, by name (the orchestrator is under <c>DefaultAgent</c>).</summary>
    public Dictionary<string, AgentDefinition> Agents { get; } = new(StringComparer.Ordinal);

    /// <summary>The runtime.</summary>
    public IAgentRuntime Runtime => Provider.GetRequiredService<IAgentRuntime>();

    /// <summary>Builds the host. <paramref name="limits"/> are extra configuration keys such as <c>Runtime:Limits:MaxDelegationDepth</c>.</summary>
    /// <param name="dataDirectory">The folder that holds <c>skills/</c> and <c>prompts/</c>.</param>
    /// <param name="limits">Extra configuration keys.</param>
    /// <param name="realClient">A real chat client for the real mode. When set, no script is installed and every agent uses <paramref name="modelId"/>.</param>
    /// <param name="modelId">The model id the agents carry (a real model in the real mode).</param>
    /// <param name="cancellationToken">Cancels the setup.</param>
    public static async Task<TeamHost> CreateAsync(
        string dataDirectory,
        IReadOnlyDictionary<string, string>? limits = null,
        IChatClient? realClient = null,
        string modelId = "scripted-model",
        CancellationToken cancellationToken = default)
    {
        var chat = new ScriptedChatClient();
        var snapshots = new ToolSnapshotChatClient(realClient ?? chat);
        var tools = new TeamTools();
        var options = new SampleOptions { ChatClient = snapshots };
        foreach (var (key, value) in limits ?? new Dictionary<string, string>())
        {
            options.Configuration[key] = value;
        }

        var services = new ServiceCollection();
        services.AddLariSampleHost(options);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var host = new TeamHost(provider, chat, snapshots, tools, dataDirectory) { ModelId = modelId };
        var tenant = SampleHostDefaults.TenantId;

        await provider.EnableSampleModulesAsync(tenant, "skills", "prompts").ConfigureAwait(false);
        await provider.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(tools, cancellationToken: cancellationToken).ConfigureAwait(false);
        await provider.InitializeLariCoreHostAsync(
            provider.GetRequiredService<IConfiguration>(),
            defaultAgentOptions: DefaultAgentOptions.CreateCore(SampleHostDefaults.ChatClientName, modelId),
            bootstrapTenantId: tenant,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await host.LoadCatalogsAsync(cancellationToken).ConfigureAwait(false);
        await host.RegisterUsersAsync(cancellationToken).ConfigureAwait(false);
        await host.RegisterAgentsAsync(cancellationToken).ConfigureAwait(false);
        if (realClient is null)
        {
            TeamScript.Install(chat);
        }

        return host;
    }

    /// <summary>Loads the skills (<c>SKILL.md</c> files) and the prompts of <c>data/</c> into the tenant's catalogs.</summary>
    private async Task LoadCatalogsAsync(CancellationToken cancellationToken)
    {
        var codec = Provider.GetRequiredService<ISkillMarkdownCodec>();
        var skills = Provider.GetRequiredService<ISkillCatalog>();
        foreach (var file in Directory.GetFiles(Path.Combine(DataDirectory, "skills"), "*.md").Order(StringComparer.Ordinal))
        {
            var decoded = codec.Decode(await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false));
            await skills.UpsertAsync(
                decoded.Skill with { TenantId = SampleHostDefaults.TenantId, SourceFormat = SkillSourceFormat.ImportedMarkdown },
                cancellationToken).ConfigureAwait(false);
        }

        var prompts = Provider.GetRequiredService<IPromptCatalog>();
        foreach (var file in Directory.GetFiles(Path.Combine(DataDirectory, "prompts"), "*.md").Order(StringComparer.Ordinal))
        {
            await prompts.UpsertAsync(
                new PromptDefinition
                {
                    Key = Path.GetFileNameWithoutExtension(file),
                    DisplayName = Path.GetFileNameWithoutExtension(file),
                    Content = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false),
                    TenantId = SampleHostDefaults.TenantId
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RegisterUsersAsync(CancellationToken cancellationToken)
    {
        foreach (var (id, profileIds) in new (string, string[])[] { (TeamUsers.Staff, [BuiltInAccessProfiles.OperatorId]), (TeamUsers.Visitor, []) })
        {
            // Both may run tools; only the Operator profile carries the role the billing agent requires.
            await SampleAccess.SeedUserAsync(
                Provider, id, $"{id}@example.test", id, profileIds, [LariPermissions.ToolsExecute], SampleHostDefaults.TenantId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RegisterAgentsAsync(CancellationToken cancellationToken)
    {
        var registry = Provider.GetRequiredService<IMutableAgentRegistry>();
        var all = await Provider.GetRequiredService<InMemoryToolRegistry>().ListAsync(ToolQuery.All, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ToolDescriptor> Pick(params string[] names) => all.Where(tool => names.Contains(tool.Name)).ToList();

        AgentDefinition Make(
            string name, string description, string prompt, IReadOnlyList<ToolDescriptor>? agentTools = null,
            IReadOnlyList<AgentId>? targets = null, IReadOnlyList<string>? skillKeys = null,
            IReadOnlyList<string>? roles = null, IReadOnlyList<string>? knowledge = null)
            => AgentDefinitions.CreateDefault(
                name, description, prompt, tools: agentTools ?? [], knowledgeBases: knowledge ?? [],
                chatClientName: SampleHostDefaults.ChatClientName, modelId: ModelId,
                requiredRoles: roles ?? [], delegationTargets: targets ?? [],
                skillBindings: (skillKeys ?? []).Select(key => new AgentSkillBinding(key)).ToList(),
                tenantId: SampleHostDefaults.TenantId);

        const string grounding = "${{prompt:team.evidence-grounding}}";
        var billing = Make(
            "billing", "Answers invoice and refund questions.",
            $"{TeamScript.Marker("billing")} You handle billing. {grounding} Your skills:\n${{{{agent.skillIndex}}}}",
            Pick("get_invoice"), skillKeys: ["team.refund-policy"], roles: [TeamUsers.BillingRole], knowledge: ["billing-faq"]);
        var shipping = Make(
            "shipping", "Answers delivery and parcel questions.",
            $"{TeamScript.Marker("shipping")} You handle shipping. {grounding} Your skills:\n${{{{agent.skillIndex}}}}",
            Pick("track_parcel"), skillKeys: ["team.shipping-sla"], knowledge: ["shipping-faq"]);
        var triage = Make(
            "triage", "Splits a request between billing and shipping.",
            $"{TeamScript.Marker("triage")} You split requests. {grounding} Your skills:\n${{{{agent.skillIndex}}}}",
            Pick("classify_request"), targets: [billing.Id, shipping.Id], skillKeys: ["team.triage-rubric"], knowledge: ["support-faq"]);

        // Small agents for the refusal cases: a self target, a target outside its list, and a two-agent cycle.
        var pong = Make("pong", "Part of a cycle.", $"{TeamScript.Marker("pong")} Delegate back to ping.");
        var loner = Make("loner", "Has no delegation targets.", $"{TeamScript.Marker("loner")} Try to delegate to billing.");
        // ping also targets loner so that loner has an incoming edge and stays out of the orchestrator's first-level catalog.
        // researcher opted into copies of itself; it is also a target of ping only to stay out of that catalog.
        var researcher = Make(
            "researcher", "Reads with a copy of itself.",
            $"{TeamScript.Marker("researcher")} Send a copy of yourself to read, then continue it.", Pick("track_parcel"))
            with { AllowSelfDelegation = true, AllowDelegationContinuation = true };
        var ping = Make("ping", "Part of a cycle.", $"{TeamScript.Marker("ping")} Delegate to pong.", targets: [pong.Id, loner.Id, researcher.Id]);
        pong = pong with { DelegationTargets = [ping.Id] };
        var solo = Make("solo", "Delegates to itself.", $"{TeamScript.Marker("solo")} Delegate to yourself.");
        solo = solo with { DelegationTargets = [solo.Id] };

        foreach (var agent in new[] { billing, shipping, triage, ping, pong, solo, loner, researcher })
        {
            await registry.RegisterAsync(agent, cancellationToken).ConfigureAwait(false);
            Agents[agent.Name] = agent;
        }

        var orchestrator = (await ((IAgentRegistry)registry).ListAsync(SampleHostDefaults.TenantId, cancellationToken).ConfigureAwait(false))
            .Single(agent => agent.Kind == AgentKind.BuiltInDefaultOrchestrator);
        Agents["DefaultAgent"] = orchestrator;
    }

    /// <summary>Runs an agent for a user and returns the events of the whole delegation tree, in order.</summary>
    public async Task<IReadOnlyList<AgentRunEvent>> RunAsync(string agentName, string userId, string input, CancellationToken cancellationToken = default)
    {
        var request = new AgentRunRequest(Agents[agentName].Id, input) { TenantId = SampleHostDefaults.TenantId, UserId = userId };
        var events = new List<AgentRunEvent>();
        await foreach (var evt in Runtime.RunAsync(request, cancellationToken).ConfigureAwait(false))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>The tool names offered to the model on a recorded request (including delegation tools), as they were at that call.</summary>
    public IReadOnlyList<string> OfferedTools(ScriptedRequest request) => Snapshots.Snapshots[request.Index];

    /// <summary>The tools offered on a call in the order they were sent to the model.</summary>
    public IReadOnlyList<string> OfferedToolsInOrder(ScriptedRequest request) => Snapshots.OrderedSnapshots[request.Index];

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await Provider.DisposeAsync().ConfigureAwait(false);
}
