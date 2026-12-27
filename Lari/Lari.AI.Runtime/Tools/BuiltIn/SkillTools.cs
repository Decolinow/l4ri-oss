using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Built-in <c>search_skills</c>/<c>read_skill</c> tools. Only offered to an agent with at
/// least one <see cref="AgentDefinition.SkillBindings"/> entry —
/// <see cref="Lari.AI.Runtime.Agents.Application.InMemoryAgentRuntime.GetAIFunctionsAsync"/>
/// adds both tool names when that list is non-empty. <c>read_skill</c>'s
/// only side effect is recording activation in <see cref="ISkillActivationStore"/>;
/// placeholder expansion of the returned instructions and the resulting
/// tool-set expansion both happen elsewhere in the runtime, not here.
/// </summary>
public sealed class SkillTools(
    ISkillCatalog skillCatalog,
    ISkillActivationStore activationStore,
    IRunStore runStore,
    IAgentRegistry agentRegistry,
    IChatSessionStore? sessionStore = null,
    int maxActiveSkillsPerConversation = RuntimeLimits.DefaultMaxActiveSkillsPerConversation,
    IEmbeddingGeneratorProvider? embeddings = null,
    IModelCallUsageRecorder? usageRecorder = null,
    Lari.AI.Core.Identity.Ports.ISystemSettingsStore? systemSettings = null)
{
    /// <summary>Name of the tool that searches skills.</summary>
    public const string SearchSkillsToolName = "search_skills";
    /// <summary>Name of the tool that loads a skill.</summary>
    public const string ReadSkillToolName = "read_skill";

    private const string NotAvailableMessage =
        "That skill is not available for this agent.";

    private const string ConversationLimitPrefix = "This conversation already has ";

    /// <summary>
    /// True when <paramref name="response"/> is the refusal <c>read_skill</c> returns when the conversation already holds the most
    /// active skills it may. Such a read activated nothing.
    /// </summary>
    public static bool IsConversationLimitRefusal(string response)
        => response.StartsWith(ConversationLimitPrefix, StringComparison.Ordinal);

    /// <summary>The <c>search_skills</c> tool: finds skills of the agent that match the query.</summary>
    [LariTool(
        SearchSkillsToolName, Annotation = "Looking for a skill for ${query}",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Searches this agent's associated skill catalog for a skill matching the query. Returns candidate skill keys and one-line descriptions only — call read_skill with the chosen key to load its full instructions and tools.")]
    public async Task<string> SearchSkills(
        ToolInvocationContext context,
        [Description("The task or question to find a matching skill for.")] string query,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAgentAsync(context, cancellationToken);
        var boundKeys = BoundSkillKeys(agent);
        if (boundKeys.Count == 0)
        {
            return "No skills are associated with this agent.";
        }

        var catalog = await skillCatalog.ListAsync(context.TenantId, cancellationToken: cancellationToken);
        var terms = QueryTerms(query);

        var available = catalog
            .Where(skill => skill.IsEnabled && boundKeys.Contains(skill.Key))
            .ToList();
        var matches = available
            .Select(skill => (Skill: skill, Score: Score(skill, terms)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Skill.Key, StringComparer.Ordinal)
            .ToList();

        if (matches.Count > 0)
        {
            var shown = matches.Take(MaxSearchResults).Select(candidate => $"- {candidate.Skill.Key}: {candidate.Skill.Description}").ToList();
            return matches.Count > shown.Count
                ? string.Join('\n', shown) + $"\n... {matches.Count - shown.Count} more matching skills were not listed ({matches.Count} in total); search again with more specific words to narrow them down."
                : string.Join('\n', shown);
        }

        // Nothing matched (a query in another language, or only filler words): a small catalog is cheaper to show whole than to
        // leave the agent without a way to choose.
        if (available.Count is > 0 and <= FullIndexMaxSkills)
        {
            return "No skill matched the query. The skills available to this agent are:\n"
                + string.Join('\n', available
                    .OrderBy(skill => skill.Key, StringComparer.Ordinal)
                    .Select(skill => $"- {skill.Key}: {skill.Description}"));
        }

        var closest = await RankByMeaningAsync(available, query, context.TenantId, cancellationToken);
        return closest is null
            ? "No matching skill found."
            : "No skill matched the words of the query. The closest skills by meaning are:\n"
                + string.Join('\n', closest.Select(skill => $"- {skill.Key}: {skill.Description}"));
    }

    // Words do not cross languages; the host's embedding model does. Null when there is none or it cannot answer.
    private async Task<IReadOnlyList<SkillDefinition>?> RankByMeaningAsync(
        IReadOnlyList<SkillDefinition> skills, string query, string tenantId, CancellationToken cancellationToken)
    {
        if (embeddings is null || skills.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        try
        {
            string[] texts = [query, .. skills.Select(skill => $"{skill.DisplayName}. {skill.Description}")];
            await using var hold = await SupportingModelCalls.BeginAsync(
                usageRecorder, EmbeddingUsagePurpose.RagSearch, texts.Sum(text => (long)text.Length) / 4 + 1, cancellationToken);
            var generator = await embeddings.GetGeneratorAsync(null, tenantId, cancellationToken);
            var vectors = await generator.GenerateAsync(texts, cancellationToken: cancellationToken);
            var wanted = vectors[0].Vector;
            return skills
                .Select((skill, index) => (Skill: skill, Score: Cosine(wanted.Span, vectors[index + 1].Vector.Span)))
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Skill.Key, StringComparer.Ordinal)
                .Take(MaxSearchResults)
                .Select(candidate => candidate.Skill)
                .ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static double Cosine(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        double dot = 0, leftLength = 0, rightLength = 0;
        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            dot += left[index] * right[index];
            leftLength += left[index] * left[index];
            rightLength += right[index] * right[index];
        }

        return leftLength == 0 || rightLength == 0 ? 0 : dot / Math.Sqrt(leftLength * rightLength);
    }

    /// <summary>
    /// The <c>read_skill</c> tool: loads the instructions of a skill and grants the tools it declares.
    /// </summary>
    [LariTool(
        ReadSkillToolName, Annotation = "Loading skill ${key}",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Loads a skill's full instructions by key and grants access to the tools it declares for the rest of this conversation, so a skill read in an earlier turn does not need to be read again. Call this only after search_skills (or the skill index) identifies the right key — do not read a skill speculatively.")]
    public async Task<string> ReadSkill(
        ToolInvocationContext context,
        [Description("The exact skill key to load, as returned by search_skills or listed in the skill index.")] string key,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAgentAsync(context, cancellationToken);
        var binding = agent?.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled && string.Equals(candidate.SkillKey, key.Trim(), StringComparison.OrdinalIgnoreCase));
        if (binding is null)
        {
            return NotAvailableMessage;
        }

        var skill = await skillCatalog.GetAsync(key, context.TenantId, cancellationToken);
        if (skill is null || !skill.IsEnabled)
        {
            return NotAvailableMessage;
        }

        // The organization's limit, else the host's.
        var maxActive = (systemSettings is null ? null : (await systemSettings.GetAsync(context.TenantId, cancellationToken))?.RunLimits.MaxActiveSkills)
            ?? maxActiveSkillsPerConversation;
        string? evicted = null;
        // The conversation keeps the skill: the session record is what a later run of the same session restores. A run without a
        // session (a one-off run, a delegated child, which has none of its own) and a limit of 0 keep the skill for this run only.
        if (sessionStore is not null
            && maxActive > 0
            && Guid.TryParse(context.SessionId, out var sessionId))
        {
            var activation = new SessionSkillActivation(agent!.Id, skill.Key, skill.Version, skill.TenantId ?? string.Empty, DateTimeOffset.UtcNow);
            var outcome = await sessionStore.ActivateSkillAsync(
                sessionId, context.TenantId, activation, maxActive, cancellationToken);
            if (outcome == SkillActivationOutcome.LimitReached)
            {
                // The conversation is full: the skill that has been active the longest and was not loaded in this run makes room,
                // so a long conversation can still switch to the skill it needs now.
                evicted = await EvictOldestAsync(sessionStore, sessionId, context, cancellationToken);
                if (evicted is not null)
                {
                    outcome = await sessionStore.ActivateSkillAsync(
                        sessionId, context.TenantId, activation, maxActive, cancellationToken);
                }
            }

            if (outcome == SkillActivationOutcome.LimitReached)
            {
                return $"{ConversationLimitPrefix}{maxActive} active skills, the most it can hold, so '{skill.Key}' was not loaded. Continue with the skills already active.";
            }
        }

        await activationStore.ActivateAsync(context.RunId, skill.Key, cancellationToken);
        return evicted is null
            ? skill.Instructions
            : $"[Skill '{evicted}' was unloaded from this conversation to make room; read it again if you need it.]\n\n{skill.Instructions}";
    }

    private async Task<string?> EvictOldestAsync(
        IChatSessionStore store, Guid sessionId, ToolInvocationContext context, CancellationToken cancellationToken)
    {
        var session = await store.GetAsync(sessionId, context.TenantId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var loadedInThisRun = await activationStore.GetActivatedSkillKeysAsync(context.RunId, cancellationToken);
        var oldest = session.ActiveSkills
            .Where(entry => !loadedInThisRun.Contains(entry.SkillKey))
            .OrderBy(entry => entry.ActivatedAt)
            .FirstOrDefault();
        if (oldest is null)
        {
            return null;
        }

        await store.RemoveActiveSkillsAsync(sessionId, context.TenantId, oldest.AgentId, [oldest.SkillKey], cancellationToken);
        return oldest.SkillKey;
    }

    private async Task<AgentDefinition?> ResolveAgentAsync(
        ToolInvocationContext context, CancellationToken cancellationToken)
    {
        var run = await runStore.GetAsync(context.RunId, context.TenantId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        return await agentRegistry.GetAsync(run.AgentId, run.TenantId, AgentDraftVersions.PinOf(run.VersionId), cancellationToken);
    }

    private static HashSet<string> BoundSkillKeys(AgentDefinition? agent) =>
        agent is null
            ? []
            : agent.SkillBindings
                .Where(binding => binding.IsEnabled)
                .Select(binding => binding.SkillKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> QueryTerms(string query) =>
        Tokenize(query).Where(term => term.Length > 2 && !StopWords.Contains(term)).Distinct(StringComparer.Ordinal).ToList();

    private static int Score(SkillDefinition skill, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        var primary = Tokenize($"{skill.Key} {skill.DisplayName} {string.Join(' ', skill.Tags)}").ToHashSet(StringComparer.Ordinal);
        var description = Tokenize(skill.Description).ToHashSet(StringComparer.Ordinal);
        var score = 0;
        foreach (var term in terms)
        {
            if (primary.Contains(term))
            {
                score += PrimaryWeight;
            }
            else if (description.Contains(term))
            {
                score += DescriptionWeight;
            }
        }

        return score;
    }

    /// <summary>Lower-cased words with accents removed, so "reconciliação" and "reconciliacao" are the same word.</summary>
    private static IEnumerable<string> Tokenize(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var word = new StringBuilder();
        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                word.Append(char.ToLowerInvariant(character));
            }
            else if (word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            yield return word.ToString();
        }
    }

    private const int FullIndexMaxSkills = 20;
    private const int MaxSearchResults = 10;
    private const int PrimaryWeight = 3;
    private const int DescriptionWeight = 1;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "how", "with", "from", "that", "this", "are", "not", "you", "your", "use", "when", "what", "can",
        "que", "como", "para", "com", "uma", "uns", "por", "dos", "das", "nao", "mais",
        "los", "las", "una", "del", "con", "por", "como", "que",
    };
}
