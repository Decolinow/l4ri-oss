using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>Reports the usage of a supporting model call (HyDE, reranker, entity extractor) to the ledger, if a recorder is wired.</summary>
internal static class SupportingModelCalls
{
    /// <summary>
    /// The budget gate, taken before a supporting call is made and disposed after its usage was reported. Throws
    /// <see cref="SupportingCallBlockedException"/> when a budget is used up.
    /// </summary>
    public static ValueTask<IAsyncDisposable> BeginAsync(
        IModelCallUsageRecorder? recorder, EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken)
        => recorder is null
            ? ValueTask.FromResult<IAsyncDisposable>(IModelCallUsageRecorder.NoHold.Instance)
            : recorder.BeginCallAsync(purpose, estimatedTokens, cancellationToken);

    /// <summary>The size a supporting call is held at: the characters of its prompt divided by four plus the output it may produce.</summary>
    public static long Estimate(string prompt, long maxOutputTokens)
        => (prompt?.Length ?? 0) / 4 + Math.Max(0, maxOutputTokens);

    public static ValueTask ReportAsync(
        IModelCallUsageRecorder? recorder,
        EmbeddingUsagePurpose purpose,
        IChatClient client,
        ChatResponse response,
        CancellationToken cancellationToken,
        string? requestedModelId = null)
    {
        if (recorder is null)
        {
            return ValueTask.CompletedTask;
        }

        var metadata = client.GetService<ChatClientMetadata>();
        // The model the call asked for is recorded when the provider does not echo one back, so a chosen model is priced as itself.
        var model = response.ModelId
            ?? (string.IsNullOrWhiteSpace(requestedModelId) ? null : requestedModelId)
            ?? metadata?.DefaultModelId;
        // Only a call a provider reports a tier for takes the tier overload; every other call records exactly as before.
        return PricingServiceTiers.Read(response.AdditionalProperties) is { } tier
            ? recorder.RecordAsync(purpose, metadata?.ProviderName, model, response.Usage, tier, cancellationToken)
            : recorder.RecordAsync(purpose, metadata?.ProviderName, model, response.Usage, cancellationToken);
    }
}
