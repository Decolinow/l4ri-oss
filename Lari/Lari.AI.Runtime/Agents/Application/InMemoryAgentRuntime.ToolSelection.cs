using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Lari.AI.Runtime.Agents.Application;

// Which tools, skills and delegation targets a run is offered.
public sealed partial class InMemoryAgentRuntime
{
    // Only a tool the agent declares or a pre-activated skill grants counts for the memory instruction: one that a skill adds later
    // would change the system prompt between turns and lose the provider's cached prefix. Such a skill says it in its own instructions.
    private async ValueTask<bool> GrantsMemorySearchAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        if (agent.Tools.Any(tool => string.Equals(tool.Name, MemorySearchToolName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var binding in agent.SkillBindings.Where(binding => binding.IsEnabled && binding.PreActivated))
        {
            var (preActivated, _) = await EvaluateSkillAsync(agent, binding.SkillKey, null, tenantId, cancellationToken);
            if (preActivated?.GrantedTools.Contains(MemorySearchToolName, StringComparer.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<bool> OffersGrantedMemorySearchAsync(
        AgentDefinition agent, AttemptToolGateway gateway, string tenantId, CancellationToken cancellationToken)
        => await GrantsMemorySearchAsync(agent, tenantId, cancellationToken)
            && (await gateway.ListHostToolsAsync(cancellationToken))
                .Any(tool => string.Equals(tool.Name, MemorySearchToolName, StringComparison.OrdinalIgnoreCase));

    private async Task<IReadOnlyList<AIFunction>> GetAIFunctionsAsync(
        AgentDefinition agent,
        AgentRunId runId,
        string tenantId,
        string userId,
        string? sessionId,
        CancellationToken cancellationToken,
        bool offersUserQuestions = false,
        bool unattended = false,
        string? knowledgeScope = null)
    {
        var functions = new List<AIFunction>();
        var offersBackgroundTool = false;

        if (_toolRegistry != null)
        {
            // Only explicit agent tools are visible on the first model turn.
            // Runtime/file/memory/knowledge capabilities are progressive skills;
            // their descriptors are added only after the agent reads the matching
            // skill for this run. The descriptor is still resolved and authorized
            // through the same policy as any other tool.
            var toolNames = agent.Tools
                .Select(t => t.Name)
                .ToList();
            if (agent.KnowledgeBases.Count > 0)
            {
                toolNames.Add("search_knowledge_base");
                toolNames.Add("search_document");
            }

            // Skills: search_skills/read_skill are only offered to an agent with at least one catalog association. A skill's own
            // AllowedTools join the list at its very end (see below) once the agent has read the skill in this run or an earlier
            // turn of the conversation.
            if (agent.SkillBindings.Count > 0)
            {
                toolNames.Add(SkillTools.SearchSkillsToolName);
                toolNames.Add(SkillTools.ReadSkillToolName);
            }

            // A run that works on a plan task reports on it and reads it, whatever its agent lists.
            if (_workPlans is not null
                && await _workPlans.FindByRunAsync(tenantId, runId.Value, cancellationToken) is not null)
            {
                toolNames.AddRange(["plan_read", "task_report", "task_note"]);
            }

            // The agent's flag alone offers report_problem, and only where nobody can be asked: listing it does not.
            toolNames.RemoveAll(name => string.Equals(name, ProblemReportTools.ToolName, StringComparison.OrdinalIgnoreCase));
            if (unattended && agent.AllowProblemReports)
            {
                toolNames.Add(ProblemReportTools.ToolName);
            }

            var deferrable = new List<int>();
            foreach (var name in toolNames.Distinct())
            {
                // The registry is the authoritative source for discovered/reflection tools,
                // but an AgentDefinition may intentionally carry a static descriptor for a
                // custom IToolInvoker (and this is also how lightweight hosts provide tools in
                // tests). Preserve that explicit declaration without making every registry tool
                // visible to every agent.
                var descriptor = await ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
                if (descriptor != null
                    && await ShouldExposeToolAsync(agent, descriptor, tenantId, userId, cancellationToken))
                {
                    AIFunction function = new DescriptorAIFunction(descriptor);
                    // Only the agent's own module and MCP tools: the tools a skill adds were just asked for.
                    if ((agent.ToolExposureMode ?? _contextOptions.ToolExposureMode) == ToolExposureMode.Deferred
                        && (descriptor.OwnerModule is not null || descriptor.FromMcpServer))
                    {
                        deferrable.Add(functions.Count);
                    }

                    functions.Add(function);
                    offersBackgroundTool |= descriptor.ExecutionMode == ToolExecutionMode.Background;
                }
            }

            // A short list is sent whole: searching it would cost more than it saves.
            if (deferrable.Count >= _contextOptions.DeferredToolsMinimum)
            {
                foreach (var index in deferrable)
                {
                    functions[index] = new DeferredAIFunction((AIFunction)functions[index], ThinkingReplay.SearchDeferredKey);
                }
            }

            // An agent that can start a background action must also be able to ask what became of it: the result is never added to the
            // run, so these two read-only tools are the only way back. They are offered with the first background tool.
            if (offersBackgroundTool && _backgroundActions is not null)
            {
                foreach (var queryToolName in new[] { BackgroundActionTools.GetToolName, BackgroundActionTools.ListToolName })
                {
                    if (functions.Any(function => string.Equals(function.Name, queryToolName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var queryDescriptor = await ResolveToolDescriptorAsync(agent, queryToolName, tenantId, cancellationToken);
                    if (queryDescriptor != null
                        && await ShouldExposeToolAsync(agent, queryDescriptor, tenantId, userId, cancellationToken))
                    {
                        functions.Add(new DescriptorAIFunction(queryDescriptor));
                    }
                }
            }
        }

        // 2. Expose delegation targets as synthetic functions,
        // one per allowed target, so the model can request a handoff the
        // same way it requests any other tool.
        foreach (var (target, functionName) in NameDelegationFunctions(
            await ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken, knowledgeScope)))
        {
            functions.Add(new DelegateAIFunction(target.Id, target.Name, target.Description, functionName));
        }

        if (agent.AllowSelfDelegation)
        {
            // A copy is not offered another copy of itself: its chain already names the agent twice.
            var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
            if ((run?.DelegationChain.Count(id => id == agent.Id) ?? 0) <= 1
                && !functions.Any(function => string.Equals(function.Name, DelegateAIFunction.SelfName, StringComparison.OrdinalIgnoreCase)))
            {
                functions.Add(DelegateAIFunction.ForSelf(agent.Id, agent.Name, agent.SelfDelegationModels));
            }
        }

        if (agent.AllowDelegationContinuation
            && functions.OfType<DelegateAIFunction>().Any()
            && !functions.Any(function => string.Equals(function.Name, DelegateAIFunction.ContinueName, StringComparison.OrdinalIgnoreCase)))
        {
            functions.Add(DelegateAIFunction.ForContinuation(agent.Id));
        }

        // Before the skill tools, which grow during a run.
        await AddRecallMemoryFunctionAsync(functions, agent, tenantId, cancellationToken);

        // The tools of the active skills come last, in the order the skills were first activated. That is where AppendOnlyTools puts the
        // tools of a skill read in the middle of a run, so the list a later turn starts with is the list the earlier turn ended with and
        // the provider's cached prefix (tools, system, messages) stays valid. Every tool still goes through the descriptor resolution and
        // the exposure checks of any other tool: a skill can narrow, never widen, what the caller may use.
        if (_toolRegistry != null && agent.SkillBindings.Count > 0)
        {
            var active = await ResolveActiveSkillsAsync(agent, runId, sessionId, userId, tenantId, cancellationToken);
            var skillOffersBackgroundTool = false;
            foreach (var (name, descriptor) in await ResolveSkillToolsAsync(agent, active, tenantId, userId, cancellationToken))
            {
                if (descriptor is not null && !functions.Any(function => string.Equals(function.Name, name, StringComparison.Ordinal)))
                {
                    functions.Add(new DescriptorAIFunction(descriptor));
                    skillOffersBackgroundTool |= descriptor.ExecutionMode == ToolExecutionMode.Background;
                }
            }

            // A skill that grants a background tool brings the two query tools with it, right after it, as the first background tool of
            // an agent always does.
            if (skillOffersBackgroundTool && _backgroundActions is not null)
            {
                foreach (var queryToolName in new[] { BackgroundActionTools.GetToolName, BackgroundActionTools.ListToolName })
                {
                    if (functions.Any(function => string.Equals(function.Name, queryToolName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var queryDescriptor = await ResolveToolDescriptorAsync(agent, queryToolName, tenantId, cancellationToken);
                    if (queryDescriptor != null
                        && await ShouldExposeToolAsync(agent, queryDescriptor, tenantId, userId, cancellationToken))
                    {
                        functions.Add(new DescriptorAIFunction(queryDescriptor));
                    }
                }
            }
        }

        ApplyUserQuestionTool(functions, offersUserQuestions);
        return functions;
    }

    /// <summary>A catalog skill that is active for the run: its binding (which narrows the grant) and the current definition.</summary>
    private sealed record ActiveSkill(AgentSkillBinding Binding, SkillDefinition Skill)
    {
        /// <summary>The skill's <c>AllowedTools</c>, narrowed by the binding's override when it is not empty; never wider.</summary>
        public IReadOnlyList<string> GrantedTools => Binding.ToolOverride is { Count: > 0 } toolOverride
            ? Skill.AllowedTools.Intersect(toolOverride, StringComparer.OrdinalIgnoreCase).ToArray()
            : Skill.AllowedTools.ToArray();
    }

    private static bool SessionBelongsTo(ChatSession session, string userId)
        => string.IsNullOrEmpty(session.UserId) || string.Equals(session.UserId, userId, StringComparison.Ordinal);

    /// <summary>
    /// Whether the skill can be active for the agent now, and why not when it cannot. <paramref name="stored"/> is the conversation's
    /// record of the activation: a different version or owner (a tenant override of a shared skill) than the one that was read drops it.
    /// </summary>
    private async ValueTask<(ActiveSkill? Active, string? DropReason)> EvaluateSkillAsync(
        AgentDefinition agent,
        string skillKey,
        SessionSkillActivation? stored,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var binding = agent.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled && string.Equals(candidate.SkillKey, skillKey, StringComparison.OrdinalIgnoreCase));
        if (binding is null)
        {
            return (null, "binding-removed");
        }

        var skill = await _skillCatalog.GetAsync(skillKey, tenantId, cancellationToken);
        if (skill is null)
        {
            return (null, "skill-missing");
        }

        if (!skill.IsEnabled)
        {
            return (null, "skill-disabled");
        }

        if (stored is not null)
        {
            if (skill.Version != stored.Version)
            {
                return (null, "version-changed");
            }

            if (!string.Equals(skill.TenantId ?? string.Empty, stored.SkillTenantId ?? string.Empty, StringComparison.Ordinal))
            {
                return (null, "owner-changed");
            }
        }

        return (new ActiveSkill(binding, skill), null);
    }

    /// <summary>
    /// The skills active for the agent in this run, validated now, in a deterministic order: first the conversation's activations (the
    /// session record, in the order of first activation, only for the same agent and the session's own user), then skills read in this
    /// run that the session does not hold (a run without a session, a limit of 0), by key.
    /// </summary>
    private async ValueTask<IReadOnlyList<ActiveSkill>> ResolveActiveSkillsAsync(
        AgentDefinition agent,
        AgentRunId runId,
        string? sessionId,
        string userId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var active = new List<ActiveSkill>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Pre-activated skills come first, in the order of the agent's bindings: the same list at the start of every run.
        foreach (var binding in agent.SkillBindings.Where(binding => binding.IsEnabled && binding.PreActivated))
        {
            var (preActivated, _) = await EvaluateSkillAsync(agent, binding.SkillKey, null, tenantId, cancellationToken);
            if (preActivated is not null && seen.Add(preActivated.Skill.Key))
            {
                active.Add(preActivated);
            }
        }

        if (_sessionStore is not null && Guid.TryParse(sessionId, out var parsedSessionId)
            && await _sessionStore.GetAsync(parsedSessionId, tenantId, cancellationToken) is { } session
            && SessionBelongsTo(session, userId))
        {
            foreach (var entry in session.ActiveSkills.Where(entry => entry.AgentId.Value == agent.Id.Value))
            {
                var (skill, _) = await EvaluateSkillAsync(agent, entry.SkillKey, entry, tenantId, cancellationToken);
                if (skill is not null && seen.Add(skill.Skill.Key))
                {
                    active.Add(skill);
                }
            }
        }

        var runKeys = await _skillActivationStore.GetActivatedSkillKeysAsync(runId, cancellationToken);
        foreach (var key in runKeys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (seen.Contains(key))
            {
                continue;
            }

            var (skill, _) = await EvaluateSkillAsync(agent, key, null, tenantId, cancellationToken);
            if (skill is not null && seen.Add(skill.Skill.Key))
            {
                active.Add(skill);
            }
        }

        return active;
    }

    /// <summary>
    /// The tool names the skills grant, in order and without repeats, each with its descriptor when the caller may be offered it
    /// (registry resolution and the exposure checks) or <c>null</c> when it may not.
    /// </summary>
    private async ValueTask<IReadOnlyList<(string Name, ToolDescriptor? Descriptor)>> ResolveSkillToolsAsync(
        AgentDefinition agent,
        IReadOnlyList<ActiveSkill> active,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var tools = new List<(string, ToolDescriptor?)>();
        foreach (var name in active.SelectMany(skill => skill.GrantedTools).Distinct())
        {
            var descriptor = await ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
            tools.Add((name, descriptor != null && await ShouldExposeToolAsync(agent, descriptor, tenantId, userId, cancellationToken) ? descriptor : null));
        }

        return tools;
    }

    /// <summary>
    /// At the start of a run of a chat session: revalidates the skills earlier turns activated for this agent and removes from the
    /// session those that no longer qualify. Returns the <see cref="AgentRunEventType.SkillRestored"/> message and data, or
    /// <c>null</c> when there is nothing to report. Nothing is restored for a session of another user.
    /// </summary>
    private async ValueTask<(string Message, object Data)?> RestoreConversationSkillsAsync(
        AgentDefinition agent,
        string? sessionId,
        string userId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (agent.SkillBindings.Count == 0
            || _sessionStore is null
            || !Guid.TryParse(sessionId, out var parsedSessionId)
            || await _sessionStore.GetAsync(parsedSessionId, tenantId, cancellationToken) is not { } session
            || !SessionBelongsTo(session, userId))
        {
            return null;
        }

        var restored = new List<object>();
        var dropped = new List<object>();
        var droppedKeys = new List<string>();
        foreach (var entry in session.ActiveSkills.Where(entry => entry.AgentId.Value == agent.Id.Value))
        {
            var (skill, reason) = await EvaluateSkillAsync(agent, entry.SkillKey, entry, tenantId, cancellationToken);
            if (skill is null)
            {
                dropped.Add(new { skillKey = entry.SkillKey, reason });
                droppedKeys.Add(entry.SkillKey);
                continue;
            }

            var granted = skill.GrantedTools;
            var exposed = _toolRegistry is null
                ? []
                : (await ResolveSkillToolsAsync(agent, [skill], tenantId, userId, cancellationToken))
                    .Where(tool => tool.Descriptor is not null)
                    .Select(tool => tool.Name)
                    .ToHashSet(StringComparer.Ordinal);
            restored.Add(new
            {
                skillKey = skill.Skill.Key,
                version = skill.Skill.Version,
                grantedToolNames = granted,
                unavailableToolNames = granted.Where(name => !exposed.Contains(name)).ToArray()
            });
        }

        if (restored.Count == 0 && dropped.Count == 0)
        {
            return null;
        }

        if (droppedKeys.Count > 0)
        {
            await _sessionStore.RemoveActiveSkillsAsync(parsedSessionId, tenantId, agent.Id, droppedKeys, cancellationToken);
        }

        var message = dropped.Count == 0
            ? $"Restored {restored.Count} skill(s) active in this conversation."
            : $"Restored {restored.Count} skill(s) active in this conversation; dropped {dropped.Count} that no longer qualify.";
        return (message, new { restored, dropped });
    }

    private static bool SupportsDeferredTools(IChatClient client, string? modelId)
        => client.GetService(typeof(Func<string?, bool>), ThinkingReplay.DeferredToolsServiceKey) is Func<string?, bool> supports
            && supports(modelId);

    /// <summary>
    /// Every tool a bound skill of the agent could grant to this caller, in binding order, for a client that can declare them up
    /// front and withhold them: the tool list of the request then never changes when a skill is read. Tools the agent has on its
    /// own are not part of it. <c>null</c> when there is nothing to withhold.
    /// </summary>
    private async ValueTask<IReadOnlyList<AIFunction>?> ResolveSkillToolCatalogAsync(
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var bound = new List<ActiveSkill>();
        foreach (var binding in agent.SkillBindings.Where(binding => binding.IsEnabled))
        {
            var (skill, _) = await EvaluateSkillAsync(agent, binding.SkillKey, null, tenantId, cancellationToken);
            if (skill is not null)
            {
                bound.Add(skill);
            }
        }

        var own = agent.Tools.Select(tool => tool.Name)
            .Concat([SkillTools.SearchSkillsToolName, SkillTools.ReadSkillToolName, "search_knowledge_base", "search_document"])
            .ToHashSet(StringComparer.Ordinal);
        var descriptors = (await ResolveSkillToolsAsync(agent, bound, tenantId, userId, cancellationToken))
            .Where(tool => tool.Descriptor is not null && !own.Contains(tool.Name))
            .Select(tool => tool.Descriptor!)
            .ToList();
        if (_backgroundActions is not null && descriptors.Any(descriptor => descriptor.ExecutionMode == ToolExecutionMode.Background))
        {
            foreach (var queryToolName in new[] { BackgroundActionTools.GetToolName, BackgroundActionTools.ListToolName })
            {
                if (!own.Contains(queryToolName)
                    && await ResolveToolDescriptorAsync(agent, queryToolName, tenantId, cancellationToken) is { } query
                    && await ShouldExposeToolAsync(agent, query, tenantId, userId, cancellationToken))
                {
                    descriptors.Add(query);
                }
            }
        }

        var catalog = descriptors.DistinctBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .Select(descriptor => (AIFunction)new DescriptorAIFunction(descriptor))
            .ToList();
        return catalog.Count > 0 ? catalog : null;
    }

    /// <summary>The tool names the messages already offer through a tool result (see <see cref="ThinkingReplay.ToolAdditionsKey"/>).</summary>
    private static IReadOnlyList<string> OfferedToolNames(IEnumerable<ChatMessage> messages)
    {
        var names = new List<string>();
        foreach (var result in messages.SelectMany(message => message.Contents.OfType<FunctionResultContent>()))
        {
            if (result.AdditionalProperties?.TryGetValue(ThinkingReplay.ToolAdditionsKey, out var value) != true)
            {
                continue;
            }

            // A stored message comes back with JSON values.
            if (value is JsonElement { ValueKind: JsonValueKind.Array } array)
            {
                names.AddRange(array.EnumerateArray().Select(item => item.GetString() ?? string.Empty));
            }
            else if (value is IEnumerable<string> list)
            {
                names.AddRange(list);
            }
        }

        // In the order they were first offered.
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The tool list to send when skill tools are withheld: the other tools as offered, then the whole catalog in a fixed order.
    /// A catalog tool is withheld unless it is active and no message offers it (a pre-activated skill, or an activation whose
    /// result was compacted away), in which case it is declared plainly. One a message offers that the caller may no longer use
    /// is left out.
    /// <para>
    /// With tool search (<see cref="ThinkingReplay.SearchDeferredKey"/>) a tool declared up front could be found before its skill
    /// is read, so nothing is declared early: a tool a message offers is appended at the end, withheld, in the order of the offers.
    /// A withheld tool is not part of the prefix the provider checks, so appending it keeps the signed reasoning and the cache.
    /// </para>
    /// </summary>
    private static IReadOnlyList<AIFunction> DeferredToolList(
        IReadOnlyList<AIFunction> functions,
        IReadOnlyList<AIFunction> catalog,
        IReadOnlyList<ChatMessage> messages)
    {
        var offered = OfferedToolNames(messages);
        var catalogNames = catalog.Select(function => function.Name).ToHashSet(StringComparer.Ordinal);
        var active = functions.ToDictionary(function => function.Name, StringComparer.Ordinal);
        var list = functions.Where(function => !catalogNames.Contains(function.Name)).ToList();
        if (functions.Any(function => function.AdditionalProperties.ContainsKey(ThinkingReplay.SearchDeferredKey)))
        {
            var offeredSet = offered.ToHashSet(StringComparer.Ordinal);
            list.AddRange(catalog
                .Where(declared => !offeredSet.Contains(declared.Name) && active.ContainsKey(declared.Name))
                .Select(declared => active[declared.Name]));
            list.AddRange(offered
                .Where(name => catalogNames.Contains(name) && active.ContainsKey(name))
                .Select(name => (AIFunction)new DeferredAIFunction(active[name], ThinkingReplay.DeferLoadingKey, ThinkingReplay.AppendedKey)));
            return list;
        }

        foreach (var declared in catalog)
        {
            var isActive = active.TryGetValue(declared.Name, out var current);
            var isOffered = offered.Contains(declared.Name);
            if (isActive)
            {
                list.Add(isOffered ? new DeferredAIFunction(current!, ThinkingReplay.DeferLoadingKey) : current!);
            }
            else if (!isOffered)
            {
                list.Add(new DeferredAIFunction(declared, ThinkingReplay.DeferLoadingKey));
            }
        }

        return list;
    }

    /// <summary>A tool that is declared to the provider and withheld from the model until the conversation offers it.</summary>
    private sealed class DeferredAIFunction(AIFunction inner, params string[] markers) : AIFunction
    {
        public override string Name => inner.Name;

        public override string Description => inner.Description;

        public override JsonElement JsonSchema => inner.JsonSchema;

        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            markers.ToDictionary(marker => marker, _ => (object?)true);

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => inner.InvokeAsync(arguments, cancellationToken);
    }

    /// <summary>
    /// The tool list for the next model round: every tool of the previous round that is still offered keeps its position
    /// (and takes its fresh definition), then the tools offered for the first time follow in their resolved order. A tool
    /// that is no longer offered is dropped. Providers that bind signed reasoning to the request prefix (Anthropic) refuse
    /// the earlier reasoning when the tools before the new messages are reordered.
    /// </summary>
    internal static IReadOnlyList<AIFunction> AppendOnlyTools(IReadOnlyList<AIFunction> previous, IReadOnlyList<AIFunction> current)
    {
        var currentByName = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in current)
        {
            currentByName.TryAdd(function.Name, function);
        }

        var merged = new List<AIFunction>(current.Count);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in previous)
        {
            if (currentByName.TryGetValue(function.Name, out var fresh) && placed.Add(function.Name))
            {
                merged.Add(fresh);
            }
        }

        foreach (var function in current)
        {
            if (placed.Add(function.Name))
            {
                merged.Add(function);
            }
        }

        return merged;
    }

    /// <summary>
    /// The function name each delegation target is offered under. Two targets that normalise to the same name are told apart
    /// by the start of their ids, so the names are unique and provider-safe.
    /// </summary>
    private static IReadOnlyList<(AgentDefinition Target, string FunctionName)> NameDelegationFunctions(IReadOnlyList<AgentDefinition> targets)
    {
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        return targets
            .Select(target => (target, ToolFunctionName.MakeUnique(
                ToolFunctionName.Normalize("delegate_to_" + target.Name), usedNames, target.Id.Value.ToString("N"))))
            .ToList();
    }

    /// <summary>
    /// The agents <paramref name="agent"/> may delegate to for this caller: its explicit targets, its first-level agents or
    /// the discovered agents of the tenant, narrowed to enabled agents of the same tenant (or system-shared) that the caller
    /// is permitted to run. Shared by the model loop and by the external CLI bridge so both honour the same delegation edges.
    /// </summary>
    private async ValueTask<IReadOnlyList<AgentDefinition>> ResolveDelegationTargetsAsync(
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken,
        string? knowledgeScope = null)
    {
        var targetIds = agent.DelegationTargets.Distinct().ToList();
        if (agent.DelegationMode == AgentDelegationMode.FirstLevelAgents
            && _agentTopologyResolver is not null)
        {
            var snapshot = await _agentTopologyResolver.ResolveAsync(
                tenantId,
                userId,
                agent.Id,
                cancellationToken);
            targetIds = snapshot.FirstLevelAgents
                .Select(summary => summary.Id)
                .Distinct()
                .ToList();
        }
        else if (agent.AutoDelegateToAllAgents)
        {
            var discovered = (await _agentRegistry.ListAsync(tenantId, cancellationToken))
                .Where(candidate => candidate.IsEnabled && candidate.Id != agent.Id)
                .OrderByDescending(candidate => candidate.CreatedAt)
                .Select(candidate => candidate.Id)
                .Where(candidateId => !targetIds.Contains(candidateId))
                .Take(Math.Max(0, _runtimeLimits.MaxAutoDelegationTargets))
                .ToList();
            targetIds.AddRange(discovered);
        }

        var targets = new List<AgentDefinition>();
        foreach (var targetAgentId in targetIds)
        {
            var target = await _agentRegistry.GetAsync(targetAgentId, tenantId, null, cancellationToken);
            if (target is null
                || !target.IsEnabled
                || !KnowledgeScope.IsVisible(target, knowledgeScope)
                || (!string.IsNullOrWhiteSpace(target.TenantId)
                    && !target.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (_contextOptions.ToolExposureMode != ToolExposureMode.Always
                && !await CanRunDelegatedAgentAsync(target, tenantId, userId, cancellationToken))
            {
                continue;
            }

            targets.Add(target);
        }

        return targets;
    }

    /// <summary>
    /// Resolves the descriptor of a tool the way every call site must: the live registry decides, and
    /// the descriptor saved on the agent is only a fallback for names no registry knows. A tool that a
    /// registry knows but does not offer to this tenant (for example its module is disabled) resolves
    /// to nothing, so the saved snapshot cannot bring it back.
    /// </summary>
    private async ValueTask<ToolDescriptor?> ResolveToolDescriptorAsync(
        AgentDefinition agent,
        string name,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (_toolRegistry is not null)
        {
            var live = await _toolRegistry.GetDescriptorAsync(name, tenantId, cancellationToken);
            if (live is not null) return live;
            // Known to a registry but not available to this tenant: the snapshot must not bring it back.
            if (await _toolRegistry.GetDescriptorAsync(name, cancellationToken) is not null) return null;
        }

        return agent.Tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private async ValueTask<bool> ShouldExposeToolAsync(
        AgentDefinition agent,
        ToolDescriptor descriptor,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        // An agent's own mode can only narrow: it adds the permission filter to a server that shows everything.
        if (_contextOptions.ToolExposureMode == ToolExposureMode.Always
            && agent.ToolExposureMode is null or ToolExposureMode.Always)
        {
            return true;
        }

        var context = new ToolInvocationContext(
            "tool-exposure",
            descriptor.Name,
            "{}",
            AgentRunId.Empty,
            tenantId)
        {
            UserId = userId
        };
        return await _toolExposurePolicy.CanExecuteToolAsync(
            descriptor,
            context,
            cancellationToken);
    }

    private async ValueTask<bool> CanRunDelegatedAgentAsync(
        AgentDefinition target,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var context = new ToolInvocationContext(
            "tool-exposure",
            $"delegate_to_{target.Id.Value:N}",
            "{}",
            AgentRunId.Empty,
            tenantId)
        {
            UserId = userId
        };
        return await _toolExposurePolicy.CanRunAgentAsync(
            target,
            context,
            cancellationToken);
    }
}
