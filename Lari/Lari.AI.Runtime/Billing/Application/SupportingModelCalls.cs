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
        string? requestedModelId = null,
        long inputCharacters = 0)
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
        var tier = PricingServiceTiers.Read(response.AdditionalProperties);
        var usage = response.Usage;
        var reported = usage is not null
            && (usage.InputTokenCount is not null || usage.OutputTokenCount is not null || usage.TotalTokenCount is not null);
        if (!reported)
        {
            // The provider reported nothing: the size of the call is what the recorder estimates the tokens from.
            return recorder.RecordAsync(
                purpose, metadata?.ProviderName, model, usage, tier, new UsageSizeHint(inputCharacters, response.Text?.Length ?? 0), cancellationToken);
        }

        // Only a call a provider reports a tier for takes the tier overload; every other call records exactly as before.
        return tier is not null
            ? recorder.RecordAsync(purpose, metadata?.ProviderName, model, usage, tier, cancellationToken)
            : recorder.RecordAsync(purpose, metadata?.ProviderName, model, usage, cancellationToken);
    }

    /// <summary>
    /// The characters of <paramref name="messages"/> as the model reads them: text, reasoning, the name and arguments of tool calls and
    /// the results of tool calls. Binary parts (images, files) count for nothing. The estimate is rough on purpose.
    /// </summary>
    public static long CountCharacters(IEnumerable<ChatMessage> messages)
        => messages.Sum(message => message.Contents.Sum(CountCharacters));

    /// <summary>The characters of one part of a message; see <see cref="CountCharacters(IEnumerable{ChatMessage})"/>.</summary>
    public static long CountCharacters(AIContent content)
        => content switch
        {
            TextContent text => text.Text?.Length ?? 0,
            TextReasoningContent reasoning => reasoning.Text?.Length ?? 0,
            FunctionCallContent call => (call.Name?.Length ?? 0) + ArgumentsLength(call.Arguments),
            FunctionResultContent result => result.Result switch
            {
                null => 0,
                string value => value.Length,
                var other => other.ToString()?.Length ?? 0,
            },
            _ => 0,
        };

    private static long ArgumentsLength(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return 0;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Serialize(arguments).Length;
        }
        catch (Exception)
        {
            return arguments.Sum(pair => pair.Key.Length + (pair.Value?.ToString()?.Length ?? 0));
        }
    }
}
