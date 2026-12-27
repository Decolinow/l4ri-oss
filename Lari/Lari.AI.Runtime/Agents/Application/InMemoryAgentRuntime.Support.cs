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

// Token counting, event creation, logging and the other helpers of the loop.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>
    /// Memoizes per-message token estimates for one model loop. Messages are
    /// only mutated before they are appended to the transcript, so an entry
    /// stays valid for the life of the run; the cache is keyed by instance.
    /// </summary>
    private sealed class MessageTokenLedger(ITokenCounter tokenCounter, ServerManagedContext? serverContext)
    {
        private readonly Dictionary<ChatMessage, int> _tokensByMessage = new(ReferenceEqualityComparer.Instance);

        public int CountTokens(IReadOnlyList<ChatMessage> messages)
            => serverContext?.Count(messages, TokensOf) ?? messages.Sum(message => TokensOf(message));

        private int TokensOf(ChatMessage message)
        {
            if (!_tokensByMessage.TryGetValue(message, out var tokens))
            {
                tokens = tokenCounter.CountTokens([message]);
                _tokensByMessage[message] = tokens;
            }

            return tokens;
        }
    }

    private sealed class ObservedTokenCounter(ITokenCounter inner, Action<int> onListCount, bool exact) : IAsyncTokenCounter
    {
        public string? ProviderName => inner.ProviderName;

        public string? ModelId => inner.ModelId;

        public int CountTokens(IReadOnlyList<ChatMessage> messages)
        {
            onListCount(messages.Count);
            return inner.CountTokens(messages);
        }

        public int CountTokens(string text) => inner.CountTokens(text);

        public ValueTask<int> CountTokensAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
        {
            onListCount(messages.Count);
            return inner is IAsyncTokenCounter counter
                ? counter.CountTokensAsync(messages, cancellationToken)
                : ValueTask.FromResult(inner.CountTokens(messages));
        }

        /// <summary>Asks an exact counter for the list, so the counts that follow use it; an estimate has nothing to learn.</summary>
        public static async ValueTask PrimeAsync(ITokenCounter counter, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
        {
            if (counter is ObservedTokenCounter { Exact: true })
            {
                await ((ObservedTokenCounter)counter).CountTokensAsync(messages, cancellationToken);
            }
        }

        private bool Exact => exact;
    }

    private static bool IsPartialUsage(ChatResponseUpdate update, UsageContent usage)
        => update.AdditionalProperties?.ContainsKey("lari.usage.partial") == true
            || usage.AdditionalProperties?.ContainsKey("lari.usage.partial") == true;

    private static FunctionCallContent ToFunctionCallContent(
        ToolCallCheckpointEntry checkpoint)
    {
        IDictionary<string, object?>? arguments = null;
        if (!string.IsNullOrWhiteSpace(checkpoint.ArgumentsJson))
        {
            try
            {
                arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                    checkpoint.ArgumentsJson);
            }
            catch (JsonException)
            {
                // The original call is still represented in the checkpoint;
                // the normal validation/invocation path will report malformed
                // arguments instead of failing resume while rebuilding it.
            }
        }

        return new FunctionCallContent(
            checkpoint.CallId,
            checkpoint.ToolName,
            arguments);
    }

    private static ToolExecutionPlan? ParseToolPlan(string input)
    {
        if (input.StartsWith("tool-seq:", StringComparison.OrdinalIgnoreCase))
        {
            var ids = SplitToolCalls(input["tool-seq:".Length..]);
            return new ToolExecutionPlan("sequential", ids);
        }

        if (input.StartsWith("tool-parallel:", StringComparison.OrdinalIgnoreCase))
        {
            var ids = SplitToolCalls(input["tool-parallel:".Length..]);
            return new ToolExecutionPlan("parallel", ids);
        }

        return null;
    }

    private static IReadOnlyList<string> SplitToolCalls(string input)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var depth = 0;
        var inQuotes = false;
        var escapeNext = false;

        foreach (var ch in input)
        {
            if (escapeNext)
            {
                current.Append(ch);
                escapeNext = false;
                continue;
            }

            if (ch == '\\')
            {
                current.Append(ch);
                escapeNext = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }

            if (!inQuotes)
            {
                if (ch == '{' || ch == '[')
                {
                    depth++;
                }
                else if (ch == '}' || ch == ']')
                {
                    depth = Math.Max(0, depth - 1);
                }
                else if (ch == ',' && depth == 0)
                {
                    var token = current.ToString().Trim();
                    if (token.Length > 0)
                    {
                        tokens.Add(token);
                    }

                    current.Clear();
                    continue;
                }
            }

            current.Append(ch);
        }

        var finalToken = current.ToString().Trim();
        if (finalToken.Length > 0)
        {
            tokens.Add(finalToken);
        }

        return tokens;
    }

    private static AgentRunEvent CreateEvent(
        AgentRunId runId, long sequence, AgentRunEventType type, string message, string tenantId)
        => new(type, message, DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = tenantId,
            Sequence = sequence
        };

    private async ValueTask<AgentRunEvent?> CreateSkillEventAsync(
        AgentRunId runId,
        RunSequencer sequence,
        AgentDefinition agent,
        string tenantId,
        string toolName,
        IDictionary<string, object?>? arguments,
        string response,
        CancellationToken cancellationToken)
    {
        if (toolName == SkillTools.SearchSkillsToolName)
        {
            var query = GetStringArgument(arguments, "query") ?? string.Empty;
            var matchedKeys = response
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith("- ", StringComparison.Ordinal))
                .Select(line => line[2..].Split(':', 2)[0].Trim())
                .Where(key => key.Length > 0)
                .ToArray();
            return CreateEvent(
                runId,
                await sequence.NextAsync(),
                AgentRunEventType.SkillSearchPerformed,
                $"Skill search completed for query '{query}'.",
                tenantId) with
            {
                Data = new { query, matchedKeys }
            };
        }

        if (toolName != SkillTools.ReadSkillToolName)
        {
            return null;
        }

        var key = GetStringArgument(arguments, "key")?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (SkillTools.IsConversationLimitRefusal(response))
        {
            // The skill was not activated, so there is nothing to announce.
            return null;
        }

        var binding = agent.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled
            && string.Equals(candidate.SkillKey, key, StringComparison.OrdinalIgnoreCase));
        var skill = binding is null
            ? null
            : await _skillCatalog.GetAsync(key, tenantId, cancellationToken);
        if (binding is null || skill is null || !skill.IsEnabled)
        {
            return null;
        }

        var grantedToolNames = binding.ToolOverride is { Count: > 0 } toolOverride
            ? skill.AllowedTools.Intersect(toolOverride, StringComparer.OrdinalIgnoreCase).ToArray()
            : skill.AllowedTools.ToArray();
        return CreateEvent(
            runId,
            await sequence.NextAsync(),
            AgentRunEventType.SkillActivated,
            $"Skill '{skill.Key}' activated.",
            tenantId) with
        {
            Data = new { skillKey = skill.Key, grantedToolNames }
        };
    }

    private void DebugLog(string message, params object?[] args)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug(message, args);
        }
    }

    /// <summary>Marks an exception the runtime has already logged, so the run end and the background dispatch do not log it again.</summary>
    private const string LoggedKey = "lari.logged";

    /// <summary>
    /// A failure that comes from the provider, the model or the caller's own request rather than from a defect in the host: a
    /// <see cref="LariException"/> of any category but <see cref="LariErrorCategory.InternalError"/> (rate limit, quota, 400, 402, ...)
    /// a stalled stream and a module that is off or not configured for the tenant. It is an operational event: a Warning without a stack trace.
    /// </summary>
    private static bool IsOperationalFailure(Exception exception)
        => FailureClassification.Classify(exception) is FailureLogKind.Operational or FailureLogKind.ModuleRefusal;

    /// <summary>
    /// Logs a failed run once: a Warning (no stack trace, with the category) for an operational failure, an Error with the exception for
    /// an unexpected one. The exception is marked, so a later call for the same exception writes nothing.
    /// </summary>
    private void LogRunFailureOnce(Exception exception, string message, params object?[] args)
    {
        if (exception.Data.Contains(LoggedKey))
        {
            return;
        }

        exception.Data[LoggedKey] = true;
        if (!IsOperationalFailure(exception))
        {
            ErrorLog(exception, message, args);
            return;
        }

        var category = exception is LariException lari ? lari.Category.ToString() : exception.GetType().Name;
        _logger?.LogWarning(message + " Category={Category} Reason={Reason}", [.. args, category, exception.Message]);
    }

    /// <summary>A tool that failed because of what the model sent (invalid arguments) or an operational failure (a module that is off, a provider refusal) is a Warning without a stack trace; any other failure is an Error.</summary>
    private void ToolFailureLog(Exception error, string message, params object?[] args)
    {
        if (error is ArgumentException || IsOperationalFailure(error))
        {
            _logger?.LogWarning(message + " Reason={Reason}", [.. args, error.Message]);
            return;
        }

        ErrorLog(error, message, args);
    }

    private void ErrorLog(Exception exception, string message, params object?[] args)
    {
        if (_logger?.IsEnabled(LogLevel.Error) == true)
        {
            _logger.LogError(exception, message, args);
        }
    }

    private static int GetStringArgumentLength(
        IDictionary<string, object?>? arguments,
        string argumentName)
        => arguments is not null
            && arguments.TryGetValue(argumentName, out var value)
            && value is not null
            ? value.ToString()?.Length ?? 0
            : 0;

    private static string? GetStringArgument(
        IDictionary<string, object?>? arguments,
        string argumentName)
        => arguments is not null
            && arguments.TryGetValue(argumentName, out var value)
            && value is not null
            ? value.ToString()
            : null;

    private static IEnumerable<string> ChunkResponse(string input)
    {
        var response = $"Echo: {input}";
        for (var i = 0; i < response.Length; i += 8)
        {
            yield return response[i..Math.Min(i + 8, response.Length)];
        }
    }

    /// <summary>
    /// The output a budget hold counts for a model call: the agent's own limit, or the output reserved in the context budget when the
    /// agent sets none (such a call sends no cap, so this is an estimate and the committed usage is the actual one).
    /// </summary>
    internal static int ResolveHoldOutputTokens(int? agentMaxOutputTokens, int reservedOutputTokens)
        => agentMaxOutputTokens is > 0 ? agentMaxOutputTokens.Value : reservedOutputTokens;

    // Holds what the model call can cost against the currency budgets: its input at the input price and its output cap (none
    // when the agent sets no cap) at the output price. A model without a price is left to the unpriced model policy.
    private async ValueTask<GenerationBudgetReservation?> ReserveModelCallCostAsync(
        AgentDefinition agent,
        string tenantId,
        string? userId,
        ChatClientMetadata? metadata,
        long inputTokens,
        int outputTokens,
        decimal advisorCost,
        string? advisorCurrency,
        CancellationToken cancellationToken)
    {
        var provider = metadata?.ProviderName ?? agent.ChatClientName;
        var model = string.IsNullOrWhiteSpace(agent.ModelId) ? metadata?.DefaultModelId : agent.ModelId;
        if (_pricingService is null || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model)
            || await _pricingService.GetPricingAsync(provider, model, cancellationToken) is not { } pricing)
        {
            return null;
        }

        var cost = (inputTokens * pricing.PricePer1MInput + Math.Max(0, outputTokens) * pricing.PricePer1MOutput) / 1_000_000m;
        // The advisor consultations the call may still make are part of what it can cost.
        if (string.Equals(advisorCurrency, pricing.Currency, StringComparison.OrdinalIgnoreCase)) cost += advisorCost;
        try
        {
            return await _budgetService!.ReserveGenerationCostAsync(
                tenantId, string.IsNullOrEmpty(userId) ? null : userId, agent.Id.Value.ToString(), cost, pricing.Currency, cancellationToken);
        }
        catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
        {
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"The model call was not sent (pre-flight check): its estimated cost of {cost.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture)} {pricing.Currency}, counting the whole output cap, does not fit the currency budget. {ex.Message}");
        }
    }

    /// <summary>
    /// Applies the atomic $inc (<see cref="IChatSessionStore.IncrementUsageAsync"/>) to the session's usage/cost cache without the caller waiting on it. Deliberately fire-and-forget: the increment is still atomic
    /// and correct whenever it lands, it just doesn't sit in the hot path
    /// deciding whether this call may proceed (that decision already happened,
    /// using the cache snapshot read before this was dispatched). Failures are
    /// logged, not thrown — a lagging/missed cache update degrades to "budget
    /// projection is a little more stale," not a broken run.
    /// </summary>
    private async Task UpdateSessionUsageCacheAsync(
        Guid sessionId,
        string tenantId,
        string providerName,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        bool unpriced = false)
    {
        try
        {
            await _sessionStore!.IncrementUsageAsync(
                sessionId, tenantId, providerName, modelId, usageDelta, costDelta, currency, CancellationToken.None);
            if (unpriced)
            {
                await _sessionStore.IncrementUnpricedCallsAsync(
                    sessionId, tenantId, providerName, modelId, 1, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to update the usage/cost cache for session {SessionId}; the durable ledger entry was " +
                "already recorded, so no accounting data is lost, but budget projections for this session may " +
                "read a stale total until a future commit succeeds.",
                sessionId);
        }
    }

    /// <summary>
    /// The session a delegated child's usage belongs to: the parent's (the child has no session of its own), or <c>null</c> for any
    /// other run.
    /// </summary>
    private static Guid? ParentSessionOf(AgentRunRequest request)
        => request.ParentRunId is not null
            && string.IsNullOrEmpty(request.SessionId)
            && Guid.TryParse(request.WorkspaceSessionId, out var parentSession)
                ? parentSession
                : null;

    private sealed record ToolExecutionPlan(string Mode, IReadOnlyList<string> ToolUseIds);

    // Numbers the events of one run: from the process-wide counter, or from the shared allocator when this run can have a publisher in
    // another process (an agent with a background tool, the one case where a foreign process publishes on the run's stream). The seed is
    // the larger of what the bus and the durable event history hold: the bus forgets a run (its stream expires), and a resume that
    // seeded from the bus alone would renumber from 1 over the stored history.
    // The number of a hook run event: from the shared allocator when the run uses one (an agent with a background tool, where another
    // process publishes on the same stream), else from the process-wide counter of the run that every local publisher draws from.
    private async ValueTask<long> NextHookSequenceAsync(AgentRunId runId, CancellationToken cancellationToken)
    {
        var counter = RunSequenceLedger.Default.For(runId);
        return _sequenceAllocator is { IsShared: true } shared
            ? await shared.NextAsync(runId, counter.Current, cancellationToken)
            : counter.Next();
    }

    private async ValueTask<RunSequencer> SeqForAsync(AgentRunId runId, AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        var last = await _runEventBus.GetLastSequenceAsync(runId, cancellationToken);
        if (_runEventStore is not null)
        {
            last = Math.Max(last, await _runEventStore.GetLastSequenceAsync(runId, cancellationToken));
        }

        var shared = _sequenceAllocator is { IsShared: true } && await MayHaveBackgroundToolAsync(agent, tenantId, cancellationToken)
            ? _sequenceAllocator
            : null;
        return new RunSequencer(runId, RunSequenceLedger.Default.For(runId), last, shared);
    }

    // True when another process can publish events on this agent's runs: it has a background tool (resolved like the model loop
    // resolves them), or skills that can grant one once read. Without a background action service nothing publishes from outside.
    private async ValueTask<bool> MayHaveBackgroundToolAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        if (_backgroundActions is null)
        {
            return false;
        }

        if (agent.SkillBindings.Count > 0)
        {
            return true;
        }

        foreach (var tool in agent.Tools)
        {
            var descriptor = await ResolveToolDescriptorAsync(agent, tool.Name, tenantId, cancellationToken);
            if (descriptor?.ExecutionMode == ToolExecutionMode.Background)
            {
                return true;
            }
        }

        return false;
    }
}
