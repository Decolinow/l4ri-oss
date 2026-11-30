using System.Diagnostics.Metrics;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// Metrics of the Anthropic provider. The meter is registered with the OpenTelemetry meters
/// (<c>LariOpenTelemetryExtensions</c>); labels are a fixed vocabulary, never a run, user, tenant or model.
/// </summary>
public static class AnthropicDiagnostics
{
    /// <summary>Name of the <see cref="System.Diagnostics.Metrics.Meter"/> that carries the adapter counters: <c>Lari.AI.Providers.Anthropic</c>.</summary>
    public const string MeterName = "Lari.AI.Providers.Anthropic";

    /// <summary>The API refused a replayed thinking block because it is bound to a different prefix (system, tools, earlier messages).</summary>
    public const string ReasonBindingMismatch = "binding_mismatch";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>
    /// Requests repeated once without their thinking blocks, labelled <c>reason</c>. Zero is the expected value on the
    /// normal path: the runtime clears the signed payload at compaction, so a non-zero count means a prefix changed in a way it
    /// did not account for.
    /// </summary>
    public static readonly Counter<long> ThinkingBlocksDroppedCounter = Meter.CreateCounter<long>(
        "lari.anthropic.thinking_blocks_dropped",
        unit: "{request}",
        description: "Anthropic requests repeated without thinking blocks because a signed block was bound to a different prefix");

    internal static void RecordThinkingBlocksDropped(string reason)
        => ThinkingBlocksDroppedCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
