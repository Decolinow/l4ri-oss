using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.AI;

namespace Lari.Samples.LongTask;

/// <summary>A model call was refused because its worst case does not fit in what is left of the spend cap.</summary>
public sealed class SpendCapExceededException(string message) : InvalidOperationException(message);

/// <summary>
/// Money spent and held against a cap, in USD. A meter with a parent also counts against the parent, so a case cap sits inside the
/// cap of the whole measurement.
/// </summary>
public sealed class SpendMeter
{
    private readonly object _gate;
    private readonly SpendMeter? _parent;
    private decimal _spent;
    private decimal _held;
    private long _inputTokens;
    private long _outputTokens;
    private bool _refused;

    /// <summary>Creates a meter with a cap in USD, optionally inside <paramref name="parent"/>.</summary>
    public SpendMeter(decimal capUsd, SpendMeter? parent = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capUsd);
        CapUsd = capUsd;
        _parent = parent;
        _gate = parent?._gate ?? new object();
    }

    /// <summary>The most that may be spent.</summary>
    public decimal CapUsd { get; }

    /// <summary>What the finished calls cost.</summary>
    public decimal SpentUsd { get { lock (_gate) return _spent; } }

    /// <summary>Input tokens of the finished calls, cached ones included.</summary>
    public long InputTokens { get { lock (_gate) return _inputTokens; } }

    /// <summary>Output tokens of the finished calls.</summary>
    public long OutputTokens { get { lock (_gate) return _outputTokens; } }

    /// <summary>True when a call was refused by this meter or by a parent of it while asked through this one.</summary>
    public bool Refused { get { lock (_gate) return _refused; } }

    /// <summary>Holds <paramref name="amountUsd"/> here and in every parent, or nothing when one of them has no room.</summary>
    public bool TryReserve(decimal amountUsd)
    {
        lock (_gate)
        {
            for (var meter = this; meter is not null; meter = meter._parent)
            {
                if (meter._spent + meter._held + amountUsd <= meter.CapUsd) continue;
                _refused = true;
                return false;
            }

            for (var meter = this; meter is not null; meter = meter._parent) meter._held += amountUsd;
            return true;
        }
    }

    /// <summary>Releases a hold and counts what the call really cost.</summary>
    public void Settle(decimal reservedUsd, decimal actualUsd, long inputTokens, long outputTokens)
    {
        lock (_gate)
        {
            for (var meter = this; meter is not null; meter = meter._parent)
            {
                meter._held -= reservedUsd;
                meter._spent += actualUsd;
                meter._inputTokens += inputTokens;
                meter._outputTokens += outputTokens;
            }
        }
    }
}

/// <summary>
/// The hard spend cap: before every call it holds the worst the call can cost (the request size counted generously, plus the whole
/// output limit) and refuses the call when that does not fit. A call that ends without a usage report keeps its worst case.
/// </summary>
public sealed class SpendGuardClient(
    IChatClient inner, SpendMeter meter, IPricingProvider pricing, string defaultModel, int maxOutputTokens,
    CancellationTokenSource? stop = null) : DelegatingChatClient(inner)
{
    private readonly DefaultCostCalculator _calculator = new();

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var (limited, price, reserved) = await ReserveAsync(list, options, cancellationToken);
        using var linked = Link(cancellationToken);
        ChatResponse? response = null;
        try
        {
            response = await base.GetResponseAsync(list, limited, linked.Token);
            return response;
        }
        finally
        {
            Settle(price, reserved, response?.Usage);
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var (limited, price, reserved) = await ReserveAsync(list, options, cancellationToken);
        using var linked = Link(cancellationToken);
        var updates = new List<ChatResponseUpdate>();
        var completed = false;
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(list, limited, linked.Token))
            {
                updates.Add(update);
                yield return update;
            }

            completed = true;
        }
        finally
        {
            // A stream cut short may have reported only part of its usage, so it keeps the worst case.
            Settle(price, reserved, completed ? updates.ToChatResponse().Usage : null);
        }
    }

    private CancellationTokenSource Link(CancellationToken cancellationToken)
        => CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop?.Token ?? CancellationToken.None);

    private async Task<(ChatOptions Options, ModelPricing Price, decimal Reserved)> ReserveAsync(
        IReadOnlyList<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        stop?.Token.ThrowIfCancellationRequested();
        var limited = options?.Clone() ?? new ChatOptions();
        limited.ModelId ??= defaultModel;
        limited.MaxOutputTokens = Math.Min(limited.MaxOutputTokens ?? maxOutputTokens, maxOutputTokens);

        // A model without a price cannot be capped, so it is not called.
        var price = await pricing.GetPricingAsync(limited.ModelId, cancellationToken)
            ?? throw new SpendCapExceededException($"There is no price for model '{limited.ModelId}', so its cost cannot be capped.");
        var input = price.Tiers?.Select(t => t.PricePer1MInput).Append(price.PricePer1MInput).Max() ?? price.PricePer1MInput;
        var output = price.Tiers?.Select(t => t.PricePer1MOutput).Append(price.PricePer1MOutput).Max() ?? price.PricePer1MOutput;
        // Twice the input price is the dearest way to send a token (a one-hour cache write).
        var reserved = (Estimate(messages, limited) * input * 2 + limited.MaxOutputTokens.Value * output) / 1_000_000m;
        if (meter.TryReserve(reserved)) return (limited, price, reserved);

        stop?.Cancel();
        throw new SpendCapExceededException(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The next call could cost {reserved:0.####} USD, more than what is left of the spend cap."));
    }

    private void Settle(ModelPricing price, decimal reserved, UsageDetails? usage)
    {
        if (usage is null)
        {
            meter.Settle(reserved, reserved, 0, 0);
            return;
        }

        int Count(string key) => usage.AdditionalCounts is { } counts && counts.TryGetValue(key, out var value) ? (int)value : 0;
        var tokens = new TokenUsage(
            (int)(usage.InputTokenCount ?? 0), (int)(usage.OutputTokenCount ?? 0), (int)(usage.CachedInputTokenCount ?? 0),
            Count("cache_write_input_tokens"), null, Count("cache_write_1h_input_tokens"));
        meter.Settle(reserved, _calculator.Calculate(tokens, price), tokens.BillableInputTokens, tokens.OutputTokens);
    }

    // About two characters to a token, on purpose more than a tokenizer would count.
    private static long Estimate(IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        long characters = options.Instructions?.Length ?? 0;
        foreach (var content in messages.SelectMany(m => m.Contents))
        {
            characters += content switch
            {
                TextContent text => text.Text.Length,
                TextReasoningContent reasoning => reasoning.Text.Length + (reasoning.ProtectedData?.Length ?? 0),
                FunctionCallContent call => call.Name.Length + JsonSerializer.Serialize(call.Arguments).Length,
                FunctionResultContent result => JsonSerializer.Serialize(result.Result).Length,
                _ => 2000
            };
        }

        foreach (var tool in options.Tools?.OfType<AIFunctionDeclaration>() ?? [])
        {
            characters += tool.Name.Length + tool.Description.Length + tool.JsonSchema.GetRawText().Length;
        }

        if (options.ResponseFormat is ChatResponseFormatJson { Schema: { } schema }) characters += schema.GetRawText().Length;
        return characters / 2 + 2000;
    }
}
