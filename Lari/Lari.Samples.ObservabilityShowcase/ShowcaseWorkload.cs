using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.ObservabilityShowcase;

/// <summary>The outcome of one scripted run.</summary>
/// <param name="Agent">The agent name.</param>
/// <param name="Completed">True when the run ended with <c>RunCompleted</c>.</param>
/// <param name="Failed">True when the run ended with <c>RunFailed</c>.</param>
public sealed record WorkloadRun(string Agent, bool Completed, bool Failed);

/// <summary>
/// The scripted workload: a support agent that calls a retrieval tool, a triage agent that delegates to a specialist, and
/// an agent whose model call fails. The model is a <see cref="ScriptedChatClient"/> played by rules keyed on a marker in
/// each agent's system prompt, so the order of the calls does not matter.
/// </summary>
public sealed class ShowcaseWorkload
{
    /// <summary>The logger category of the sample's own log lines.</summary>
    public const string LogCategory = "Lari.Samples.ObservabilityShowcase.Workload";

    internal const string CollectionName = "runbooks";
    internal const string DeskAgent = "support-desk";
    internal const string TriageAgent = "triage-desk";
    internal const string SpecialistAgent = "runbook-specialist";
    internal const string FaultyAgent = "flaky-upstream";

    private readonly IServiceProvider _services;
    private readonly ILogger _log;

    /// <summary>Creates the workload over a built service provider that called <c>AddLariSampleHost</c>.</summary>
    public ShowcaseWorkload(IServiceProvider services, ILoggerFactory loggerFactory)
    {
        _services = services;
        _log = loggerFactory.CreateLogger(LogCategory);
    }

    /// <summary>Adds the rules that play the model of the four agents to <paramref name="chat"/>.</summary>
    public static void ScriptModel(ScriptedChatClient chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        chat.WhenRequest(request =>
        {
            if (request.Contains("ROLE=desk"))
            {
                return request.LastToolResultText.Length == 0
                    ? ScriptStep.ToolCall("lookup_runbook", new Dictionary<string, object?> { ["question"] = "queue backlog" })
                    : ScriptStep.Text("Scale the consumer group by two instances and wait five minutes.");
            }

            if (request.Contains("ROLE=triage"))
            {
                var delegateTool = request.Options?.Tools?.Select(tool => tool.Name)
                    .FirstOrDefault(name => name.StartsWith("delegate_to_", StringComparison.Ordinal));
                return request.LastToolResultText.Length == 0 && delegateTool is not null
                    ? ScriptStep.ToolCall(delegateTool, new Dictionary<string, object?> { ["task"] = "Explain the queue backlog runbook." })
                    : ScriptStep.Text("The specialist explained the runbook.");
            }

            if (request.Contains("ROLE=specialist"))
            {
                return ScriptStep.Text("Check the dead-letter counter first.");
            }

            if (request.Contains("ROLE=faulty"))
            {
                // The upstream error text carries a synthetic credential, to show that logs and exceptions are redacted.
                throw new InvalidOperationException(
                    $"Upstream rejected the call (401). Authorization: Bearer {SyntheticSecrets.BearerToken}");
            }

            return null;
        });
    }

    /// <summary>Registers the tool, the collection with its one document and the four agents. Returns the agent ids by name.</summary>
    public async Task<IReadOnlyDictionary<string, AgentDefinition>> PrepareAsync(string runbookText, CancellationToken cancellationToken)
    {
        var tenant = SampleHostDefaults.TenantId;
        await _services.EnableSampleModulesAsync(tenant, "in-memory-vector").ConfigureAwait(false);

        var rag = _services.GetRequiredService<IRagManagementService>();
        var collection = await rag.CreateCollectionAsync(
            tenant, new SaveRagCollectionCommand(CollectionName, "Synthetic runbooks", 16), cancellationToken).ConfigureAwait(false);
        await rag.AddDocumentAsync(
            collection.Id,
            tenant,
            new SaveRagDocumentCommand("Queue backlog", null, [], 3, "runbook.md", "text/markdown", runbookText),
            cancellationToken).ConfigureAwait(false);

        var tools = _services.GetRequiredService<InMemoryToolRegistry>();
        await tools.RegisterAsync(new RunbookTools(rag, _log, tenant)).ConfigureAwait(false);
        var lookup = (await tools.ListAsync(ToolQuery.All).ConfigureAwait(false)).First(tool => tool.Name == "lookup_runbook");

        AgentDefinition Agent(string name, string marker, IReadOnlyList<ToolDescriptor>? agentTools = null, IReadOnlyList<AgentId>? targets = null)
            => AgentDefinitions.CreateDefault(
                name: name,
                description: $"{name} of the observability showcase.",
                systemPrompt: $"{marker} Answer briefly.",
                tools: agentTools ?? [],
                chatClientName: SampleHostDefaults.ChatClientName,
                modelId: "scripted-model",
                tenantId: tenant,
                delegationTargets: targets);

        var specialist = Agent(SpecialistAgent, "ROLE=specialist");
        var agents = new[]
        {
            Agent(DeskAgent, "ROLE=desk", [lookup]),
            specialist,
            Agent(TriageAgent, "ROLE=triage", targets: [specialist.Id]),
            Agent(FaultyAgent, "ROLE=faulty"),
        };
        var registry = _services.GetRequiredService<IMutableAgentRegistry>();
        foreach (var agent in agents)
        {
            await registry.RegisterAsync(agent, cancellationToken).ConfigureAwait(false);
        }

        return agents.ToDictionary(agent => agent.Name, StringComparer.Ordinal);
    }

    /// <summary>Runs one agent to its end and reports how it ended.</summary>
    public async Task<WorkloadRun> RunAsync(AgentDefinition agent, string prompt, CancellationToken cancellationToken)
    {
        var runtime = _services.GetRequiredService<IAgentRuntime>();
        // No span is opened here: the runtime nests its own spans under the run's AgentRun span, which is the root of the
        // trace when nothing else is current (in a web host the request span is the root).
        var completed = false;
        var failed = false;
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, prompt) { TenantId = SampleHostDefaults.TenantId }, cancellationToken).ConfigureAwait(false))
        {
            completed |= evt.Type == AgentRunEventType.RunCompleted;
            failed |= evt.Type == AgentRunEventType.RunFailed;
        }

        return new WorkloadRun(agent.Name, completed, failed);
    }

    /// <summary>
    /// Writes one log line per redaction rule, with the synthetic values of <see cref="SyntheticSecrets"/> in the shape
    /// each rule targets: in a property value, in a property whose name is on the deny list, and in free text.
    /// </summary>
    public void LogSensitiveValues()
    {
        _log.LogInformation(
            "Customer {Email} with CPF {Cpf} and company CNPJ {Cnpj} called from {Phone}",
            SyntheticSecrets.Email, SyntheticSecrets.Cpf, SyntheticSecrets.Cnpj, SyntheticSecrets.Phone);
        _log.LogWarning("Upstream answered 401 to the request with header {Authorization}", $"Bearer {SyntheticSecrets.BearerToken}");
        _log.LogInformation("Rotating the key {ApiKey}", SyntheticSecrets.ApiKey);
        _log.LogInformation("Provider credential seen in a free property {Credential}", SyntheticSecrets.ApiKey);
        _log.LogInformation("Session value {Session}", SyntheticSecrets.JwtShaped);
        _log.LogInformation("Retry detail {Detail}", $"retry with password={SyntheticSecrets.Password} after a timeout");
        _log.LogError("Connection failed for {Target}", SyntheticSecrets.ConnectionString);
        _log.LogInformation("Callback {Url}", $"https://hooks.example.test/notify?api_key={SyntheticSecrets.ApiKey}&page=1");
        _log.LogInformation("Queue depth is {Depth} and 3 tokens were counted", 1042);
    }

    /// <summary>
    /// Logs one error whose exception cannot be redacted (its message throws). The redaction stage drops the event and
    /// counts the failure; nothing of the original reaches a sink.
    /// </summary>
    public void LogUnredactableEvent(string canary)
        => _log.LogError(new RedactionProbeException(), "Event that cannot be redacted, canary {Canary}", canary);

    private sealed class RunbookTools(IRagManagementService rag, ILogger log, string tenant)
    {
        [Description("Searches the synthetic runbook collection and returns the best matching passage.")]
        [ToolName("lookup_runbook")]
        public async Task<string> LookupRunbookAsync([Description("What to look up.")] string question)
        {
            // This line is written while the ToolCall span is current, so it carries the trace id of the run.
            log.LogInformation(
                "Runbook lookup for customer {Email}, callback {Phone}", SyntheticSecrets.Email, SyntheticSecrets.Phone);
            var results = await rag.SearchCollectionAsync(CollectionName, tenant, question, 1).ConfigureAwait(false);
            return results.Count == 0 ? "No passage found." : $"Passage found ({results.Count} result).";
        }
    }
}

/// <summary>An exception whose <see cref="Message"/> throws, so redaction of an event that carries it fails.</summary>
public sealed class RedactionProbeException : Exception
{
    /// <summary>Always throws <see cref="RedactionProbeException"/>.</summary>
    public override string Message => throw new RedactionProbeException();
}
