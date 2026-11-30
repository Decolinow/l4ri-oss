using Lari.AI.Runtime.Agents.Application;
using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// <see cref="IPreflightEstimator"/> that computes the size of the next call of a Lari-executed agent from its definition: the system prompt
/// (counted with the token counter of the agent's provider and model), the tool schemas (the same text and the same formula as
/// <see cref="ContextBudgetManager.EstimateToolTokens"/> over the functions the runtime builds, plus the configured built-in tools), a configured
/// typical history and user turn, and the output cap (<c>MaxOutputTokens</c>, 0 when none). The token parts are a pure function of the definition
/// and the options, memoized in a bounded dictionary keyed by the agent, its version and a fingerprint of the fields the estimate reads (a tenant
/// override edits fields without a new version id), so it cannot disagree between replicas and an edited agent gets a new entry. The price is
/// looked up under the provider the runtime itself bills the model call to (the provider name of the agent's chat client, the client name when it
/// cannot be resolved) and is read at each call, so a repriced model changes the cost and not the tokens.
/// </summary>
public sealed class AgentPreflightEstimator : IPreflightEstimator
{
    private const int MaxMemoizedEstimates = 1_024;

    private readonly RuntimeContextOptions _context;
    private readonly PreflightOptions _options;
    private readonly IPricingService? _pricing;
    private readonly IChatClientProvider? _clients;
    private readonly ConcurrentDictionary<(string AgentId, string VersionId, int Fingerprint), Parts> _memo = new();

    /// <summary>Creates the estimator; the pricing service and chat client provider are optional.</summary>
    public AgentPreflightEstimator(
        RuntimeContextOptions? context = null,
        PreflightOptions? options = null,
        IPricingService? pricing = null,
        IChatClientProvider? clients = null)
    {
        _clients = clients;
        _context = context ?? new RuntimeContextOptions();
        _options = (options ?? new PreflightOptions()).Validate();
        _pricing = pricing;
    }

    private sealed record Parts(long SystemPrompt, long ToolSchemas, long Output, string? Provider, string? Model);

    /// <inheritdoc />
    public async ValueTask<PreflightEstimate?> EstimateAsync(AgentDefinition agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            // A CLI agent's hold is the size of its actual request, which the definition does not contain.
            return null;
        }

        var key = (agent.Id.Value.ToString(), agent.VersionId.ToString(), Fingerprint(agent));
        if (!_memo.TryGetValue(key, out var parts))
        {
            parts = await ComputeAsync(agent, cancellationToken).ConfigureAwait(false);
            if (_memo.Count >= MaxMemoizedEstimates)
            {
                _memo.Clear();
            }

            _memo[key] = parts;
        }

        long history = _options.TypicalHistoryTokens;
        long userTurn = _options.TypicalUserTurnTokens;
        var input = parts.SystemPrompt + parts.ToolSchemas + history + userTurn;
        var total = input + parts.Output;

        decimal? usd = null;
        string? currency = null;
        if (_pricing is not null && !string.IsNullOrWhiteSpace(parts.Provider) && !string.IsNullOrWhiteSpace(parts.Model))
        {
            var pricing = await _pricing.GetPricingAsync(parts.Provider, parts.Model, cancellationToken).ConfigureAwait(false);
            if (pricing is not null)
            {
                usd = (input * pricing.PricePer1MInput + parts.Output * pricing.PricePer1MOutput) / 1_000_000m;
                currency = pricing.Currency;
            }
        }

        return new PreflightEstimate(total, parts.SystemPrompt, parts.ToolSchemas, history, userTurn, parts.Output, usd, currency);
    }

    /// <summary>A fingerprint of the fields the estimate reads, so an override of one of them under the same version id is not served a stale figure.</summary>
    private static int Fingerprint(AgentDefinition agent)
    {
        var hash = new HashCode();
        hash.Add(agent.SystemPrompt, StringComparer.Ordinal);
        hash.Add(agent.MaxOutputTokens);
        hash.Add(agent.ChatClientName, StringComparer.Ordinal);
        hash.Add(agent.ModelId, StringComparer.Ordinal);
        foreach (var tool in agent.Tools)
        {
            hash.Add(tool.Name, StringComparer.Ordinal);
            hash.Add(tool.Description, StringComparer.Ordinal);
            hash.Add(tool.InputSchemaJson, StringComparer.Ordinal);
            foreach (var parameter in tool.Parameters)
            {
                hash.Add(parameter.Name, StringComparer.Ordinal);
                hash.Add(parameter.Description, StringComparer.Ordinal);
                hash.Add(parameter.TypeName, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }

    private async ValueTask<Parts> ComputeAsync(AgentDefinition agent, CancellationToken cancellationToken)
    {
        var provider = string.IsNullOrWhiteSpace(agent.ChatClientName) ? null : agent.ChatClientName;
        var model = string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId;
        var resolved = await ResolveMetadataAsync(agent, provider, cancellationToken).ConfigureAwait(false);
        provider = resolved?.ProviderName ?? provider;
        model ??= resolved?.DefaultModelId;
        return Compute(agent, provider, model);
    }

    private async ValueTask<ChatClientMetadata?> ResolveMetadataAsync(AgentDefinition agent, string? name, CancellationToken cancellationToken)
    {
        if (_clients is null)
        {
            return null;
        }

        try
        {
            var client = await _clients.GetClientAsync(name, string.IsNullOrEmpty(agent.TenantId) ? null : agent.TenantId, cancellationToken).ConfigureAwait(false);
            return client?.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private Parts Compute(AgentDefinition agent, string? provider, string? model)
    {
        var budget = _context.Resolve(new ChatClientMetadata(provider, null, model));
        var counter = budget.CreateTokenCounter(provider, model);
        long system = string.IsNullOrEmpty(agent.SystemPrompt) ? 0 : counter.CountTokens(agent.SystemPrompt);
        long tools = ContextBudgetManager.EstimateToolDescriptorTokens(agent.Tools, budget.CharactersPerToken) + _options.BuiltInToolTokens;
        return new Parts(system, tools, Math.Max(0, agent.MaxOutputTokens ?? 0), provider, model);
    }
}
