using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Memory.Application;
using System.ComponentModel;
using System.Text.Json;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>The memory tools of an agent: <c>save_memory</c> and <c>search_memory</c>.</summary>
public sealed class MemoryTools
{
    private readonly IMemoryService _memoryService;
    private readonly IRunStore? _runStore;
    private readonly IMemoryConfigResolver? _configResolver;

    /// <summary>Creates the tools; the run store and the configuration resolver are optional.</summary>
    public MemoryTools(
        IMemoryService memoryService,
        IRunStore? runStore = null,
        IMemoryConfigResolver? configResolver = null)
    {
        _memoryService = memoryService;
        _runStore = runStore;
        _configResolver = configResolver;
    }

    /// <summary>The <c>save_memory</c> tool: saves a fact for later conversations.</summary>
    [LariTool(
        "save_memory", Annotation = "Saving a memory",
        Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description(
        "Stores one durable memory for the authenticated user. Use only for stable, "
        + "important information that will improve future assistance, such as explicit "
        + "preferences, enduring constraints, key decisions, or facts the user asked "
        + "you to remember. Do not save routine conversation, temporary details, "
        + "secrets, credentials, tokens, or unverified assumptions.")]
    public async Task<string> SaveMemory(
        ToolInvocationContext context,
        [Description(
            "A concise, self-contained fact to remember. Include enough context to "
            + "remain understandable in a future conversation.")] string content,
        [Description(
            "Why this information is important and useful in future interactions.")]
        string reason,
        [Description(
            "A short category such as preference, constraint, decision, project, or "
            + "personal_context.")] string category = "general",
        [Description(
            "Importance from 1 (minor convenience) to 5 (critical enduring context).")]
        int importance = 3,
        [Description(
            "Optional: a few short labels (at most 8) such as the project or the topic, for example "
            + "billing or onboarding. A tag is what you chose to file the memory under.")]
        string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticatedContext(context, requireSession: true);
        var agentId = await ResolveAgentIdAsync(context, cancellationToken);
        var memory = await _memoryService.SaveAsync(
            context.TenantId,
            context.UserId,
            new SaveMemoryCommand(
                content,
                context.SessionId,
                context.RunId.Value.ToString(),
                category,
                importance,
                reason)
            {
                IdempotencyKey = $"{context.RunId.Value}:{context.ToolUseId}",
                Tags = tags
            },
            agentId,
            cancellationToken);
        return ModelFacingJson.Serialize(new
        {
            saved = true,
            memoryId = memory.Id,
            memory.SessionId,
            memory.Category,
            memory.Importance,
            tags = memory.Tags,
            message = "The relevant information was saved to the user's durable memory."
        });
    }

    /// <summary>The <c>search_memory</c> tool: searches the memories saved earlier.</summary>
    [LariTool(
        "search_memory", Annotation = "Searching memories",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description(
        "Searches durable memories belonging only to the authenticated user. Use when "
        + "a request may depend on earlier preferences, constraints, decisions, project "
        + "context, or information the user previously asked you to remember. Do not "
        + "claim a memory exists unless this tool returns it.")]
    public async Task<string> SearchMemory(
        ToolInvocationContext context,
        [Description(
            "A focused semantic query describing the prior preference, fact, decision, "
            + "or context needed for the current task.")] string query,
        [Description(
            "When true, search only memories saved during the current chat session. "
            + "Leave false to search all of this user's memories.")] bool currentSessionOnly = false,
        [Description("Maximum memories to return, from 1 to 20.")] int limit = 5,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticatedContext(context, requireSession: currentSessionOnly);
        var agentId = await ResolveAgentIdAsync(context, cancellationToken);
        var results = await _memoryService.SearchAsync(
            context.TenantId,
            context.UserId,
            query,
            currentSessionOnly ? context.SessionId : null,
            Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxFinalTopK),
            agentId,
            cancellationToken);
        if (results.Count == 0)
        {
            return ModelFacingJson.Serialize(new
            {
                found = false,
                message = "No relevant durable memory was found for this user."
            });
        }

        var config = _configResolver is null
            ? null
            : await _configResolver.ResolveAsync(
                context.TenantId,
                agentId,
                cancellationToken);
        return ModelFacingJson.Serialize(new
        {
            found = true,
            memories = results.Select(result => new
            {
                memoryId = result.Id,
                result.Content,
                relevance = result.Score,
                result.SessionId,
                result.Category,
                result.Importance,
                result.Reason,
                result.CreatedAt
            }),
            config = config is null
                ? null
                : new
                {
                    activeTiers = config.ActiveTiers
                        .Select(tier => tier.ToString())
                        .ToArray(),
                    strategy = config.Strategy.ToString(),
                    finalTopK = config.FinalTopK,
                    autoInjectIntoContext = config.AutoInjectIntoContext
                }
        });
    }

    private static void EnsureAuthenticatedContext(
        ToolInvocationContext context,
        bool requireSession)
    {
        if (string.IsNullOrWhiteSpace(context.TenantId)
            || string.IsNullOrWhiteSpace(context.UserId))
        {
            throw new InvalidOperationException(
                "Durable memory requires an authenticated tenant and user.");
        }

        if (requireSession && string.IsNullOrWhiteSpace(context.SessionId))
        {
            throw new InvalidOperationException(
                "Durable memory requires an active chat session.");
        }
    }

    private async ValueTask<AgentId?> ResolveAgentIdAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken)
    {
        if (_runStore is null)
        {
            return null;
        }

        var run = await _runStore.GetAsync(context.RunId, context.TenantId, cancellationToken);
        return run?.AgentId;
    }
}
