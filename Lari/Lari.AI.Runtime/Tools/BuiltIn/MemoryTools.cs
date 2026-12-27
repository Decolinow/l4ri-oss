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

/// <summary>
/// The memory tools of an agent: <c>save_memory</c>, <c>search_memory</c>, <c>update_memory</c> and <c>delete_memory</c>.
/// They reach only the caller's own memories, so anyone who may chat may use them: they need <c>lari.runs.execute</c>.
/// </summary>
public sealed class MemoryTools
{
    private readonly IMemoryService _memoryService;
    private readonly IRunStore? _runStore;
    private readonly IMemoryConfigResolver? _configResolver;
    private readonly Lari.AI.Core.Identity.Ports.IUserPreferencesStore? _preferences;

    /// <summary>Creates the tools; the run store and the configuration resolver are optional.</summary>
    public MemoryTools(
        IMemoryService memoryService,
        IRunStore? runStore = null,
        IMemoryConfigResolver? configResolver = null,
        Lari.AI.Core.Identity.Ports.IUserPreferencesStore? preferences = null)
    {
        _preferences = preferences;
        _memoryService = memoryService;
        _runStore = runStore;
        _configResolver = configResolver;
    }

    /// <summary>The <c>save_memory</c> tool: saves a fact for later conversations.</summary>
    [LariTool(
        "save_memory", Annotation = "Saving a memory",
        Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.RunsExecute])]
    [Description(
        "Stores one durable memory for the authenticated user. Use only for stable, "
        + "important information that will improve future assistance, such as explicit "
        + "preferences, enduring constraints, key decisions, or facts the user asked "
        + "you to remember. Do not save routine conversation, temporary details, "
        + "secrets, credentials, tokens, or unverified assumptions. When the answer lists "
        + "possibleConflicts and one of them is an older value of the same fact, call "
        + "update_memory with its memoryId and then delete_memory with the memoryId just saved.")]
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
        var similar = await FindSimilarAsync(context, content, category, agentId, cancellationToken);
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
        var conflicts = similar
            .Where(result => result.Id != memory.Id)
            .Select(result => new { memoryId = result.Id, result.Content, agentScope = result.AgentScope })
            .ToArray();
        return ModelFacingJson.Serialize(new
        {
            saved = true,
            alreadyExisted = memory.AlreadyExisted,
            possibleConflicts = memory.AlreadyExisted || conflicts.Length == 0 ? null : conflicts,
            memoryId = memory.Id,
            memory.SessionId,
            memory.Category,
            memory.Importance,
            tags = memory.Tags,
            agentScope = memory.AgentScope,
            message = memory.AlreadyExisted
                ? "This fact was already saved: no new memory was created, and the higher importance and all tags were kept."
                : "The relevant information was saved to the user's durable memory."
        });
    }

    // Memories of the same category that share most of their words with the new fact: likely an older value of it. No model call.
    private async Task<IReadOnlyList<MemorySearchResult>> FindSimilarAsync(
        ToolInvocationContext context, string content, string category, AgentId? agentId, CancellationToken cancellationToken)
    {
        var terms = SimilarityTerms(content);
        if (terms.Count < 2)
        {
            return [];
        }

        try
        {
            var results = await _memoryService.SearchAsync(
                context.TenantId, context.UserId, content, null, 5, agentId, cancellationToken);
            return results
                .Where(result => string.Equals(result.Category, category.Trim(), StringComparison.OrdinalIgnoreCase)
                    && IsSimilar(terms, SimilarityTerms(result.Content)))
                .Take(3)
                .ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A search that fails (or a query the store refuses) must not stop the save.
            return [];
        }
    }

    private static readonly MemoryTextAnalyzer EnglishTerms = new(MemoryFullTextLanguage.English);
    private static readonly MemoryTextAnalyzer PortugueseTerms = new(MemoryFullTextLanguage.Portuguese);

    // The language of a memory is not known: the stop words of both are dropped.
    private static HashSet<string> SimilarityTerms(string content)
        => PortugueseTerms.Terms(string.Join(' ', EnglishTerms.Terms(content)));

    private static bool IsSimilar(HashSet<string> first, HashSet<string> second)
    {
        var shared = first.Count(second.Contains);
        return shared >= 2 && shared * 2 >= Math.Min(first.Count, second.Count);
    }

    /// <summary>The <c>search_memory</c> tool: searches the memories saved earlier.</summary>
    [LariTool(
        "search_memory", Annotation = "Searching memories",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.RunsExecute])]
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
        CancellationToken cancellationToken = default,
        [Description("How many of the ranked memories to skip. Use the nextOffset of the previous result when it said that more memories exist.")] int offset = 0)
    {
        EnsureAuthenticatedContext(context, requireSession: currentSessionOnly);
        if ((await ChoicesAsync(context, cancellationToken)).Paused)
        {
            return ModelFacingJson.Serialize(new { found = false, message = "The user paused their memory: nothing remembered is used." });
        }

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
        var items = results.Select(result => new
        {
            memoryId = result.Id,
            result.Content,
            relevance = result.Score,
            result.SessionId,
            result.Category,
            result.Importance,
            result.Reason,
            result.CreatedAt,
            agentScope = result.AgentScope
        }).ToList();
        var skip = Math.Clamp(offset, 0, items.Count);
        var take = ToolResultBudget.CountThatFit(items.Select(item => JsonSerializer.Serialize(item).Length).ToList(), skip);
        var hasMore = skip + take < items.Count;
        return ModelFacingJson.Serialize(new
        {
            found = true,
            total = items.Count,
            shown = take,
            offset = skip,
            hasMore,
            nextOffset = hasMore ? skip + take : (int?)null,
            moreNote = hasMore
                ? $"{items.Count - skip - take} more were not shown: call search_memory again with the same query and offset={skip + take}."
                : null,
            memories = items.Skip(skip).Take(take),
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

    /// <summary>The <c>update_memory</c> tool: corrects one memory of the authenticated user.</summary>
    [LariTool(
        "update_memory", Annotation = "Updating a memory",
        Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.RunsExecute])]
    [Description(
        "Replaces the content of one durable memory of the authenticated user, by the memoryId that search_memory or save_memory "
        + "returned. Use when a saved fact changed or was wrong, instead of saving a second, contradicting memory. Never put "
        + "secrets, credentials or tokens in a memory.")]
    public async Task<string> UpdateMemory(
        ToolInvocationContext context,
        [Description("The memoryId of the memory to change, as returned by search_memory or save_memory.")] string memoryId,
        [Description("The corrected fact, concise and self-contained. It replaces the old text.")] string content,
        [Description("Optional: a new importance from 1 to 5.")] int? importance = null,
        [Description("Optional: a new category.")] string? category = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticatedContext(context, requireSession: false);
        if (string.IsNullOrWhiteSpace(memoryId))
        {
            throw new ArgumentException("A memoryId is required.", nameof(memoryId));
        }

        if (!(await ChoicesAsync(context, cancellationToken)).Remembers(context.SessionId))
        {
            return ModelFacingJson.Serialize(new
            {
                updated = false,
                memoryId = memoryId.Trim(),
                message = "The user paused their memory or asked not to remember this conversation: nothing was changed."
            });
        }

        var agentId = await ResolveAgentIdAsync(context, cancellationToken);
        var updated = await IsAnotherAgentsAsync(context, memoryId.Trim(), agentId, cancellationToken)
            ? null
            : await _memoryService.UpdateAsync(
                context.TenantId,
                context.UserId,
                memoryId.Trim(),
                new UpdateMemoryCommand(content, category, importance),
                agentId,
                cancellationToken);
        return ModelFacingJson.Serialize(new
        {
            updated = updated is not null,
            memoryId = memoryId.Trim(),
            message = updated is null
                ? "No memory with that id was found for this user."
                : "The memory was updated."
        });
    }

    /// <summary>The <c>delete_memory</c> tool: forgets one memory of the authenticated user.</summary>
    [LariTool(
        "delete_memory", Annotation = "Forgetting a memory",
        Risk = ToolRisk.Write,
        RequiresApproval = true,
        RequiredPermissions = [LariPermissions.RunsExecute])]
    [Description(
        "Deletes one durable memory of the authenticated user, by the memoryId that search_memory or save_memory returned. "
        + "Use when the user asks you to forget something or a saved fact is no longer true; then save the corrected fact "
        + "with save_memory. Only the user's own memories can be deleted.")]
    public async Task<string> DeleteMemory(
        ToolInvocationContext context,
        [Description("The memoryId of the memory to delete, as returned by search_memory or save_memory.")] string memoryId,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticatedContext(context, requireSession: false);
        if (string.IsNullOrWhiteSpace(memoryId))
        {
            throw new ArgumentException("A memoryId is required.", nameof(memoryId));
        }

        // The service deletes by (tenant, user, id), so an id of another user's memory is "not found", never deleted.
        var deleted = !await IsAnotherAgentsAsync(
                context, memoryId.Trim(), await ResolveAgentIdAsync(context, cancellationToken), cancellationToken)
            && await _memoryService.DeleteAsync(context.TenantId, context.UserId, memoryId.Trim(), cancellationToken);
        return ModelFacingJson.Serialize(new
        {
            deleted,
            memoryId = memoryId.Trim(),
            message = deleted
                ? "The memory was deleted."
                : "No memory with that id was found for this user."
        });
    }

    private ValueTask<MemoryUserChoices> ChoicesAsync(ToolInvocationContext context, CancellationToken cancellationToken)
        => MemoryUserChoices.ReadAsync(_preferences, context.TenantId, context.UserId, cancellationToken);

    // The service reads and deletes for the owner; a tool acts for an agent, so another agent's private memory is "not found".
    private async Task<bool> IsAnotherAgentsAsync(
        ToolInvocationContext context, string memoryId, AgentId? agentId, CancellationToken cancellationToken)
        => await _memoryService.GetAsync(context.TenantId, context.UserId, memoryId, cancellationToken) is { } memory
            && !MemoryVisibility.IsVisible(memory.AgentScope, MemoryVisibility.ScopeOf(agentId));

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
