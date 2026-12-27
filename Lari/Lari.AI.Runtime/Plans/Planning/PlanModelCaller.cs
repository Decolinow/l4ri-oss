using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>Prices and records the model calls made for a plan.</summary>
internal sealed class PlanCallAccounting(IPricingService? pricing, ICostCalculator? calculator, IModelCallUsageRecorder? recorder)
{
    private readonly ICostCalculator _calculator = calculator ?? new DefaultCostCalculator();

    public static IDisposable Scope(string tenantId, string userId, string? sessionId, string planId)
        => ModelCallUsageScope.Begin(new ModelCallAttribution(tenantId, userId, sessionId, planId, ModuleName: "plans"));

    /// <summary>Records the usage in the ledger and returns its cost in USD; 0 when there is no usage or no price.</summary>
    public async Task<decimal> ChargeAsync(string provider, string model, UsageDetails? usage, CancellationToken cancellationToken)
    {
        if (recorder is not null)
        {
            await recorder.RecordAsync(EmbeddingUsagePurpose.ChatCompletion, provider, model, usage, cancellationToken).ConfigureAwait(false);
        }

        if (usage is null || pricing is null
            || await pricing.GetPricingAsync(provider, model, cancellationToken).ConfigureAwait(false) is not { } price
            || !string.Equals(price.Currency, "USD", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return _calculator.Calculate(ProviderUsage.ToTokenUsage(usage), price);
    }
}

/// <summary>Which client and model the planner and the reviewer ask when nothing names a client.</summary>
internal static class PlanModelTarget
{
    public static async Task<(string? Client, string Model)> ResolveAsync(
        PlanPlanningOptions options, IDefaultAgentProviderResolver? providers, string tenantId, string? chatClientName, string modelId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(chatClientName)) return (chatClientName, modelId);

        var client = string.IsNullOrWhiteSpace(options.ChatClientName) ? null : options.ChatClientName;
        var model = string.IsNullOrWhiteSpace(options.ModelId) ? null : options.ModelId;
        if (client is null && providers is not null
            && await providers.ResolveAsync(tenantId, cancellationToken).ConfigureAwait(false) is { } resolved)
        {
            client = resolved.Provider;
            model ??= resolved.Model.Length > 0 ? resolved.Model : null;
        }

        // A model a person chose is kept; only the built-in one is replaced when its provider is not the one asked.
        var foreign = client is not null && !string.Equals(client, "anthropic", StringComparison.OrdinalIgnoreCase)
            && string.Equals(modelId, PlanConstants.DefaultPlannerModel, StringComparison.Ordinal);
        return (client, foreign ? model ?? modelId : modelId);
    }
}

/// <summary>One planner call with a JSON Schema answer, at high effort.</summary>
internal sealed class PlanModelCaller(IChatClientProvider clients, PlanCallAccounting accounting, PlanPlanningOptions options)
{
    /// <summary>Calls the model, appends its answer to <paramref name="messages"/> and returns the text and the cost.</summary>
    public async Task<(string Text, decimal CostUsd)> CallAsync(
        List<ChatMessage> messages, ChatResponseFormat format, string tenantId, string modelId, string? chatClientName,
        CancellationToken cancellationToken)
    {
        var client = await clients.GetClientAsync(chatClientName, tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No chat client is available for the planner.");
        var chat = new ChatOptions
        {
            ModelId = modelId,
            ResponseFormat = format,
            MaxOutputTokens = options.MaxOutputTokens,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High }
        };
        ChatResponse response;
        try
        {
            response = await client.GetResponseAsync(messages, chat, cancellationToken).ConfigureAwait(false);
        }
        catch (LariException exception) when (Equals(exception.Data[StructuredOutputErrors.DataKey], StructuredOutputErrors.UnsupportedCode))
        {
            // A model without structured output: ask for the schema in words.
            messages.Add(new(ChatRole.User, $"Reply with JSON only, following this schema:\n{((ChatResponseFormatJson)format).Schema}"));
            chat.ResponseFormat = null;
            response = await client.GetResponseAsync(messages, chat, cancellationToken).ConfigureAwait(false);
        }

        var metadata = client.GetService<ChatClientMetadata>();
        var cost = await accounting.ChargeAsync(
            metadata?.ProviderName ?? chatClientName ?? "unknown", response.ModelId ?? modelId, response.Usage, cancellationToken)
            .ConfigureAwait(false);
        // The whole answer goes back, reasoning blocks included, so a correction stays append-only.
        messages.AddRange(response.Messages);
        // A refused or cut answer is not parsed; the empty text fails as unreadable and keeps the cost.
        var cut = response.FinishReason == ChatFinishReason.Length || response.FinishReason == ChatFinishReason.ContentFilter;
        return (cut ? string.Empty : response.Text, cost);
    }

    /// <summary>The JSON object in an answer, or <c>null</c>.</summary>
    public static JsonElement? ReadObject(string text)
    {
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
