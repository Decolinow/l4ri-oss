using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Makes a chat call whose provider reported no token usage visible: the ledger row carries no tokens and no cost, so budgets
/// cannot count the call. Every such call is counted by <c>lari.model.usage_unreported</c> and each provider and model pair is
/// logged once per process.
/// </summary>
internal static class UnreportedUsageSignal
{
    private static readonly ConcurrentDictionary<string, byte> Warned = new(StringComparer.OrdinalIgnoreCase);

    public static void Record(ILogger? logger, string? provider, string? model)
    {
        LariDiagnostics.ModelUsageUnreportedCounter.Add(
            1,
            new KeyValuePair<string, object?>("provider", provider ?? "unknown"),
            new KeyValuePair<string, object?>("model", model ?? "unknown"));
        if (Warned.TryAdd($"{provider}|{model}", 0))
        {
            logger?.LogWarning(
                "Model {Model} of provider {Provider} reported no token usage; its calls are recorded without tokens or cost, so no budget counts them.",
                model, provider);
        }
    }
}
