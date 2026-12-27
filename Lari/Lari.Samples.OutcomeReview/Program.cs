using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.Samples.Common;

// Offline: the writer and the reviewer are scripted models.
var writer = new ScriptedChatClient().Then(
    ScriptStep.Text("We sell coffee."),
    ScriptStep.Text("Monday, solved: fresh coffee at your door. Order today."));
var reviewer = new ScriptedChatClient("scripted-reviewer").Then(
    ScriptStep.Text("""{"scores":[{"criterion":1,"score":4,"reason":"Open with the reader's problem."},{"criterion":2,"score":3,"reason":"Ask for one action."}]}"""),
    ScriptStep.Text("""{"scores":[{"criterion":1,"score":9,"reason":"Good opening."},{"criterion":2,"score":9,"reason":"Clear."}]}"""));

var agent = AgentDefinitions.CreateDefault("Writer", "Writes posts.", "You write short posts.") with
{
    Outcome = new AgentOutcome(
        [new OutcomeCriterion("Hook", "The first line makes a person stop."), new OutcomeCriterion("Action", "Ends with one clear action.")],
        MaxAttempts: 3,
        ChatClientName: "reviewer")
};
var clients = new DefaultChatClientProvider(writer);
clients.RegisterClient("reviewer", reviewer);
var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), chatClientProvider: clients);

await foreach (var runEvent in runtime.RunAsync(new AgentRunRequest(agent.Id, "Write a post about our coffee.") { TenantId = "default" }))
{
    if (runEvent.Type is AgentRunEventType.OutputDeltaProduced or AgentRunEventType.OutcomeEvaluated or AgentRunEventType.RunCompleted)
    {
        Console.WriteLine($"{runEvent.Type}: {runEvent.Message}");
    }
}
