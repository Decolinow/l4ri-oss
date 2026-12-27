using System.Text.RegularExpressions;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Runtime.Agents.Application;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.AgentTeam;

/// <summary>What a run of the example produced, for the smoke test.</summary>
/// <param name="Host">The main host (disposed when the run ends; its recorded requests stay readable).</param>
/// <param name="Tree">The staff request's events, in order.</param>
/// <param name="Notes">Facts the scenarios established, keyed by name.</param>
public sealed record TeamResult(
    TeamHost Host,
    IReadOnlyList<AgentRunEvent> Tree,
    IReadOnlyDictionary<string, string> Notes);

/// <summary>The scenario of the multi-agent example, separated from <c>Main</c> so a test can run it.</summary>
public static partial class AgentTeamApp
{
    private const string TeamRequest = "Please refund INV-7 and tell me where PARCEL-9 is.";

    /// <summary>The variable that holds the chat provider key in real mode. It is read from the environment only.</summary>
    public const string ApiKeyVariable = "OPENROUTER_API_KEY";

    /// <summary>The variable that names the real model.</summary>
    public const string ModelVariable = "LARI_SAMPLE_MODEL";

    /// <summary>Runs the example and prints it. Real mode needs a chat provider key and a model and is opt-in; see the README.</summary>
    public static async Task<int> RunAsync(
        string[] args, TextWriter output, SampleMode mode, Func<string, string?>? readVariable = null,
        string? dataDirectory = null, CancellationToken cancellationToken = default)
        => (await RunWithResultAsync(args, output, mode, readVariable, dataDirectory, cancellationToken)).ExitCode;

    /// <summary>Same as <see cref="RunAsync"/> and also returns what the run produced (null in real mode or when it was refused).</summary>
    public static async Task<(int ExitCode, TeamResult? Result)> RunWithResultAsync(
        string[] args, TextWriter output, SampleMode mode, Func<string, string?>? readVariable = null,
        string? dataDirectory = null, CancellationToken cancellationToken = default)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Multi-agent delegation with the default orchestrator", mode);
        if (mode.IsReal)
        {
            return (await RunRealAsync(console, output, mode, readVariable ?? (_ => null), dataDirectory, cancellationToken), null);
        }

        dataDirectory ??= Path.Combine(AppContext.BaseDirectory, "data");
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var host = await TeamHost.CreateAsync(dataDirectory, cancellationToken: cancellationToken);
        var registry = host.Provider.GetRequiredService<Lari.AI.Core.Agents.Ports.IAgentRegistry>();

        console.Step("The team");
        var names = host.Agents;
        string Name(AgentId id) => host.Agents.Values.Single(a => a.Id == id).Name;
        console.Table(
            "team",
            ["agent", "delegates to", "skills", "needs role"],
            new[] { "DefaultAgent", "triage", "billing", "shipping" }.Select(name => (IReadOnlyList<string>)
            [
                name,
                names[name].DelegationTargets.Count == 0 ? (name == "DefaultAgent" ? "first-level agents" : "-") : string.Join(", ", names[name].DelegationTargets.Select(Name)),
                name == "DefaultAgent" ? $"{names[name].SkillBindings.Count} built-in skills"
                    : names[name].SkillBindings.Count == 0 ? "-" : string.Join(", ", names[name].SkillBindings.Select(b => b.SkillKey)),
                names[name].RequiredRoles.Count == 0 ? "-" : string.Join(", ", names[name].RequiredRoles)
            ]).ToList());
        console.Line("refusal agents: solo (targets itself), loner (no targets), ping and pong (target each other)");
        var options = DefaultAgentOptions.CreateCore(SampleHostDefaults.ChatClientName, "scripted-model");
        await host.Provider.EnsureLariDefaultAgentAsync(options, cancellationToken);
        var orchestrators = (await registry.ListAsync(SampleHostDefaults.TenantId, cancellationToken)).Count(a => a.Kind == AgentKind.BuiltInDefaultOrchestrator);
        console.Line($"built-in orchestrators after initializing twice: {orchestrators}");
        notes["orchestrators"] = orchestrators.ToString(System.Globalization.CultureInfo.InvariantCulture);

        console.Step("Prompts and skills from the catalogs");
        var tree = await host.RunAsync("DefaultAgent", TeamUsers.Staff, TeamRequest, cancellationToken);
        var triageSystem = SystemOf(host.Chat.Requests.First(r => TeamScript.AgentOf(r) == "triage"));
        console.Line("system prompt of triage as sent (nested prompt reference expanded, skill index and knowledge base inserted):");
        var triageLines = triageSystem.Split('\n');
        foreach (var line in triageLines.TakeWhile(l => l.Length > 0).Concat(triageLines.Where(l => l.StartsWith("Authorized shared", StringComparison.Ordinal))))
        {
            console.Line("  " + line);
        }

        notes["triageSystem"] = triageSystem;
        var orchestratorSystem = SystemOf(host.Chat.Requests.First(r => TeamScript.AgentOf(r) == "DefaultAgent"));
        var catalog = orchestratorSystem.Split('\n').SkipWhile(l => !l.StartsWith("first-level agents:", StringComparison.Ordinal)).Skip(1).TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
        console.Line("first-level agents in the orchestrator's routing catalog:");
        foreach (var line in catalog)
        {
            // The formatter joins name and description with an em dash; print a plain hyphen so every console shows the same text.
            console.Line("  " + line.Replace('—', '-'));
        }

        notes["catalog"] = string.Join('\n', catalog);
        notes["prompt-cycle"] = await PromptCycleAsync(host, console, cancellationToken);

        console.Step("One request that needs two specialists (staff-1)");
        PrintTree(console, tree);
        var natives = Natives(tree);
        var root = natives[0].RunId;
        console.Line($"every child run carries the root run id: {(natives.Skip(1).All(n => n.RootRunId == root) ? "yes" : "no")}");
        console.Line($"tools that ran: {string.Join(", ", host.Tools.Log)}");

        console.Step("Skills: read_skill adds the skill's tools on the next turn");
        var billing = host.Chat.Requests.Where(r => TeamScript.AgentOf(r) == "billing").ToList();
        var offered = billing.Select(r => host.OfferedTools(r).Where(t => t is not ("search_document" or "search_knowledge_base")).ToList()).ToList();
        for (var i = 0; i < offered.Count; i++)
        {
            console.Line($"  billing call {i + 1}: {string.Join(", ", offered[i])}");
        }

        notes["billingOffered"] = string.Join('\n', offered.Select(o => string.Join(",", o)));
        console.Line("issue_credit appears only after read_skill (call 4 follows the read in call 3); delete_invoice never does, because the caller lacks billing.admin");
        var sent = billing.Select(host.OfferedToolsInOrder).ToList();
        var appendOnly = sent.Count >= 4 && sent[3].Take(sent[2].Count).SequenceEqual(sent[2]) && sent[3].Skip(sent[2].Count).SequenceEqual(["issue_credit"]);
        console.Line($"in the order sent, call 4 keeps the tools of call 3 in place and appends issue_credit at the end: {(appendOnly ? "yes" : "no")}");
        console.Line("(the list stays a prefix, so a provider that caches the prompt prefix, such as Anthropic with PromptCaching on, misses once on call 4 and reads again after it; offline there is no cache to measure)");
        notes["billingAppendOnly"] = appendOnly ? "yes" : "no";
        console.Line($"the model asked for delete_invoice anyway: {Refusal(tree, "delete_invoice")}");

        console.Step("Access: visitor-1 has no access to billing");
        var beforeVisitor = host.Chat.Requests.Count;
        var visitorTree = await host.RunAsync("DefaultAgent", TeamUsers.Visitor, TeamRequest, cancellationToken);
        var visitorRequests = host.Chat.Requests.Skip(beforeVisitor).ToList();
        var triageRequests = visitorRequests.Where(r => TeamScript.AgentOf(r) == "triage").ToList();
        var visitorTools = host.OfferedTools(triageRequests[0]).Where(t => t.StartsWith("delegate_to_", StringComparison.Ordinal)).ToList();
        console.Line($"delegation tools offered to triage for visitor-1: {string.Join(", ", visitorTools)}");
        var staffTools = host.OfferedTools(host.Chat.Requests.First(r => TeamScript.AgentOf(r) == "triage"))
            .Where(t => t.StartsWith("delegate_to_", StringComparison.Ordinal)).ToList();
        console.Line($"(for staff-1 it was {string.Join(", ", staffTools)})");
        notes["staffDelegationTools"] = string.Join(",", staffTools);
        console.Line($"the model asked for delegate_to_billing anyway: {Refusal(visitorTree, "delegate_to_billing")}");
        PrintTree(console, visitorTree);
        notes["visitorDelegationTools"] = string.Join(",", visitorTools);
        notes["visitorBilling"] = Refusal(visitorTree, "delegate_to_billing");
        notes["visitorRoutingMentionsBilling"] = SystemOf(triageRequests[0]).Contains("billing", StringComparison.OrdinalIgnoreCase)
            .ToString();
        notes["visitorOrchestratorMentionsBilling"] = SystemOf(visitorRequests.First(r => TeamScript.AgentOf(r) == "DefaultAgent"))
            .Contains("- billing", StringComparison.Ordinal).ToString();

        console.Step("Refusals: the parent continues");
        foreach (var (agent, label) in new[] { ("solo", "delegates to itself"), ("loner", "delegates to an agent outside its targets"), ("ping", "delegates in a cycle (ping, pong, ping)") })
        {
            var events = await host.RunAsync(agent, TeamUsers.Staff, "go", cancellationToken);
            var refusal = RefusalLines(events);
            console.Line($"{agent} {label}:");
            foreach (var line in refusal)
            {
                console.Line("  " + line);
            }

            console.Line($"  the parent run: {events.Last(e => e.SourceRunId is null && e.RunId == events[0].RunId).Type}");
            notes[$"refusal-{agent}"] = string.Join('\n', refusal);
            notes[$"refusal-{agent}-parent"] = events.Last(e => e.SourceRunId is null && e.RunId == events[0].RunId).Type.ToString();
        }

        console.Step("A copy of the agent, then the same copy continued");
        var before = host.Tools.Log.Count;
        var research = await host.RunAsync("researcher", TeamUsers.Staff, "go", cancellationToken);
        PrintTree(console, research);
        var ranByResearch = string.Join(", ", host.Tools.Log.Skip(before));
        console.Line($"tools that ran: {ranByResearch} (once: the continued copy kept what it had read)");
        notes["researchTools"] = ranByResearch;
        notes["researchTree"] = string.Join(",", Natives(research).Select(n => n.AgentName));

        console.Step("Limits");
        await LimitsAsync(dataDirectory, console, notes, cancellationToken);

        console.WriteResults();
        return (0, new TeamResult(host, tree, notes));
    }

    private static async Task LimitsAsync(string dataDirectory, SampleConsole console, Dictionary<string, string> notes, CancellationToken cancellationToken)
    {
        await using (var deep = await TeamHost.CreateAsync(
            dataDirectory, new Dictionary<string, string> { ["Runtime:Limits:MaxDelegationDepth"] = "1" }, cancellationToken: cancellationToken))
        {
            var events = await deep.RunAsync("DefaultAgent", TeamUsers.Staff, TeamRequest, cancellationToken);
            console.Line("MaxDelegationDepth = 1: the orchestrator may delegate to triage (depth 1) but triage may not delegate further:");
            PrintTree(console, events);
            foreach (var line in RefusalLines(events, delegationOnly: true))
            {
                console.Line("  " + line);
            }

            notes["depth"] = string.Join('\n', RefusalLines(events, delegationOnly: true));
            notes["depthTree"] = string.Join(",", Natives(events).Select(n => n.AgentName));
            console.Line($"  tools that ran: {(deep.Tools.Log.Count == 0 ? "none" : string.Join(", ", deep.Tools.Log))}");
        }

        await using (var wide = await TeamHost.CreateAsync(
            dataDirectory, new Dictionary<string, string> { ["Runtime:Limits:MaxChildAgents"] = "1" }, cancellationToken: cancellationToken))
        {
            var events = await wide.RunAsync("DefaultAgent", TeamUsers.Staff, TeamRequest, cancellationToken);
            console.Line("MaxChildAgents = 1: triage may start one child:");
            PrintTree(console, events);
            foreach (var line in RefusalLines(events, delegationOnly: true))
            {
                console.Line("  " + line);
            }

            notes["children"] = string.Join('\n', RefusalLines(events, delegationOnly: true));
            notes["childrenTree"] = string.Join(",", Natives(events).Select(n => n.AgentName));
        }
    }

    /// <summary>
    /// The real mode: one request through the orchestrator with a real model. The model, not a script, chooses the calls, so
    /// the tree can differ from run to run and the run costs money. It needs the cost confirmation, a key and a model name.
    /// </summary>
    private static async Task<int> RunRealAsync(
        SampleConsole console, TextWriter output, SampleMode mode, Func<string, string?> read, string? dataDirectory, CancellationToken cancellationToken)
    {
        if (!mode.TryConfirmCost(output))
        {
            return 2;
        }

        var key = read(ApiKeyVariable);
        var model = read(ModelVariable);
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
        {
            console.Line($"Real mode needs {ApiKeyVariable} (an OpenRouter key, entered with the secure prompt; never on a command line) and {ModelVariable} (a model id).");
            console.Line("Nothing was started.");
            return 2;
        }

        console.Line("The request, the prompts and the delegated briefs are sent to the provider; every agent of the tree makes its own paid calls.");
        using IChatClient client = new OpenRouterChatClient(new OpenRouterOptions
        {
            ApiKey = key,
            Model = model,
            SiteName = "LARI Agent Team",
            SiteUrl = "https://github.com/Decolinow/l4ri-oss"
        });
        dataDirectory ??= Path.Combine(AppContext.BaseDirectory, "data");
        await using var team = await TeamHost.CreateAsync(dataDirectory, null, client, model, cancellationToken);
        console.Step("One request through the orchestrator (real model)");
        var events = await team.RunAsync("DefaultAgent", TeamUsers.Staff, TeamRequest, cancellationToken);
        PrintTree(console, events);
        console.Line($"the run ended with {events.Last(e => e.SourceRunId is null && e.RunId == events[0].RunId).Type}");
        console.WriteResults();
        return 0;
    }

    private static async Task<string> PromptCycleAsync(TeamHost host, SampleConsole console, CancellationToken cancellationToken)
    {
        var prompts = host.Provider.GetRequiredService<IPromptCatalog>();
        foreach (var (key, other) in new[] { ("team.loop-a", "team.loop-b"), ("team.loop-b", "team.loop-a") })
        {
            await prompts.UpsertAsync(
                new PromptDefinition { Key = key, Content = "again ${{prompt:" + other + "}}", TenantId = SampleHostDefaults.TenantId },
                cancellationToken);
        }

        var looper = AgentDefinitions.CreateDefault(
            "looper", "Has a prompt that references itself.", "${{prompt:team.loop-a}}",
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: SampleHostDefaults.TenantId);
        await host.Provider.GetRequiredService<Lari.AI.Core.Agents.Ports.IMutableAgentRegistry>().RegisterAsync(looper, cancellationToken);
        host.Agents["looper"] = looper;
        string outcome;
        try
        {
            var events = await host.RunAsync("looper", TeamUsers.Staff, "go", cancellationToken);
            outcome = $"run ended with {events.Last().Type}: {events.Last().Message}";
        }
        catch (PromptExpansionException exception)
        {
            outcome = $"PromptExpansionException: {Guid8().Replace(exception.Message, "<id>")}";
        }

        console.Line($"a prompt cycle (team.loop-a and team.loop-b reference each other): {outcome}");
        return outcome;
    }

    private static string SystemOf(ScriptedRequest request)
        => request.Messages.First(m => m.Role == ChatRole.System).Text;

    private sealed record NativeRun(Guid RunId, Guid? ParentRunId, Guid? RootRunId, string AgentName);

    private static List<NativeRun> Natives(IReadOnlyList<AgentRunEvent> events)
        => events
            .Where(e => e.Type == AgentRunEventType.RunStarted && e.SourceRunId is null)
            .Select(e => new NativeRun(e.RunId.Value, e.ParentRunId?.Value, e.RootRunId?.Value, e.AgentName ?? string.Empty))
            .ToList();

    private static void PrintTree(SampleConsole console, IReadOnlyList<AgentRunEvent> events)
    {
        var natives = Natives(events);
        var labels = natives.Select((n, i) => (n.RunId, Label: $"run-{i + 1}")).ToDictionary(x => x.RunId, x => x.Label);
        var depth = new Dictionary<Guid, int>();
        console.Line("delegation tree:");
        foreach (var run in natives)
        {
            var d = run.ParentRunId is { } parent && depth.TryGetValue(parent, out var pd) ? pd + 1 : 0;
            depth[run.RunId] = d;
            var parentText = run.ParentRunId is { } p && labels.TryGetValue(p, out var pl) ? $" (parent {pl}, root {labels[natives[0].RunId]})" : " (root)";
            console.Line($"  {new string(' ', d * 2)}{labels[run.RunId]} {run.AgentName}{parentText}");
        }
    }

    private static string Refusal(IReadOnlyList<AgentRunEvent> events, string tool)
    {
        var line = RefusalLines(events).FirstOrDefault(l => l.Contains(tool, StringComparison.Ordinal));
        return line ?? "not refused";
    }

    private static List<string> RefusalLines(IReadOnlyList<AgentRunEvent> events, bool delegationOnly = false)
        => events
            .Where(e => e.SourceRunId is null
                && ((!delegationOnly && e.Type == AgentRunEventType.ToolAuthorizationDenied)
                    || (e.Type == AgentRunEventType.DelegationCompleted && e.Message.Contains("rejected", StringComparison.Ordinal))))
            .Select(e => $"{e.AgentName}: {Guid8().Replace(e.Message, "<agent>")}")
            .Distinct()
            .ToList();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex Guid8();
}
