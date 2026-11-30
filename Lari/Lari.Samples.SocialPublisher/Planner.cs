using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SocialPublisher;

/// <summary>One network a post goes to, as the campaign file describes it.</summary>
public sealed record CampaignTarget(string Network, bool Native = false, int OffsetMinutes = 0, string? Account = null);

/// <summary>One post of the campaign file: a text, a link or a video reference, and where it goes.</summary>
public sealed record CampaignPost(
    string PostId, string Kind, string Text, string? Link, string? Media, IReadOnlyList<CampaignTarget> Targets);

/// <summary>The campaign file (<c>data/campaign.json</c>).</summary>
public sealed record Campaign(string CampaignId, string Brief, IReadOnlyList<CampaignPost> Posts)
{
    /// <summary>Loads the file from the application folder.</summary>
    public static Campaign Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "data", "campaign.json");
        return JsonSerializer.Deserialize<Campaign>(
                File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("data/campaign.json is empty.");
    }
}

/// <summary>What the planner proposed for one network. The runner turns it into a publishable content.</summary>
public sealed record PostProposal(
    string PostId, string Network, string Text, string? MediaKey, DateTimeOffset? ScheduleAt, string? Link, string? Account, bool Native);

/// <summary>Collects the proposals the planner agent makes through its typed tool.</summary>
public sealed class ProposalCollector
{
    private readonly List<PostProposal> _proposals = [];

    /// <summary>The proposals, in the order they were made.</summary>
    public IReadOnlyList<PostProposal> Proposals => _proposals;

    internal void Add(PostProposal proposal) => _proposals.Add(proposal);
}

/// <summary>
/// The typed tool of the <c>campaign-planner</c> agent. The arguments are validated here, and the result is read from
/// the collector, never from the model's text.
/// </summary>
public sealed class PlannerTools(ProposalCollector collector)
{
    /// <summary>Records one proposed post, or returns a message that names the problem.</summary>
    [Description("Proposes one post: network, text, an optional stored media key, an optional ISO 8601 schedule instant, an optional link, an optional social account id, and whether the network schedules it natively.")]
    [ToolName("propose_post")]
    public string ProposePost(
        string postId,
        string network,
        string text,
        string? mediaKey = null,
        string? scheduleAt = null,
        string? link = null,
        string? account = null,
        bool native = false)
    {
        if (!Networks.All.Contains(network, StringComparer.Ordinal))
        {
            return $"rejected: unknown network '{network}'.";
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return "rejected: the text is empty.";
        }

        DateTimeOffset? at = null;
        if (!string.IsNullOrWhiteSpace(scheduleAt))
        {
            if (!DateTimeOffset.TryParse(scheduleAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return $"rejected: '{scheduleAt}' is not an ISO 8601 instant.";
            }

            at = parsed;
        }

        collector.Add(new PostProposal(postId, network, text, mediaKey, at, link, account, native));
        return $"accepted: {postId} for {network}.";
    }
}

/// <summary>The scripted planner: the model of the offline run plays the campaign file as tool calls.</summary>
public static class CampaignPlanner
{
    /// <summary>Builds a scripted model that proposes every target of the campaign, then says it is done.</summary>
    public static ScriptedChatClient ScriptFor(Campaign campaign, DateTimeOffset start)
    {
        var calls = campaign.Posts.SelectMany(post => post.Targets.Select(target =>
        {
            var schedule = target.OffsetMinutes > 0 ? start.AddMinutes(target.OffsetMinutes).ToString("O", CultureInfo.InvariantCulture) : null;
            var arguments = new Dictionary<string, object?>
            {
                ["postId"] = post.PostId,
                ["network"] = target.Network,
                ["text"] = post.Text,
                ["mediaKey"] = post.Media,
                ["scheduleAt"] = schedule,
                ["link"] = post.Link,
                ["account"] = target.Account,
                ["native"] = target.Native
            };
            return ("propose_post", (IDictionary<string, object?>?)arguments);
        })).ToArray();
        return new ScriptedChatClient("planner-model")
            .Then(ScriptStep.ToolCalls(calls))
            .Then(ScriptStep.Text($"I proposed {calls.Length} posts for {campaign.CampaignId}."));
    }

    /// <summary>Registers the planner agent and its tool, runs it once and returns what it proposed.</summary>
    public static async Task<IReadOnlyList<PostProposal>> PlanAsync(
        IServiceProvider provider, Campaign campaign, CancellationToken cancellationToken)
    {
        var collector = new ProposalCollector();
        var tools = provider.GetRequiredService<InMemoryToolRegistry>();
        await tools.RegisterAsync(new PlannerTools(collector), cancellationToken: cancellationToken);
        var tool = (await tools.ListAsync(ToolQuery.All, cancellationToken)).First(t => t.Name == "propose_post");
        var agent = AgentDefinitions.CreateDefault(
            name: "campaign-planner",
            description: "Drafts one post per network from a campaign brief.",
            systemPrompt: "Propose one post per target of the brief with the propose_post tool. Never attach media to a text-only network.",
            tools: [tool],
            chatClientName: SampleHostDefaults.ChatClientName,
            modelId: "planner-model",
            tenantId: SampleHostDefaults.TenantId);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);

        await foreach (var evt in provider.GetRequiredService<IAgentRuntime>().RunAsync(
            new AgentRunRequest(agent.Id, $"Plan the campaign {campaign.CampaignId}: {campaign.Brief}")
            {
                TenantId = SampleHostDefaults.TenantId
            }, cancellationToken))
        {
            if (evt.Type is AgentRunEventType.RunFailed)
            {
                throw new InvalidOperationException("The planner run failed: " + evt.Message);
            }
        }

        return collector.Proposals;
    }
}
