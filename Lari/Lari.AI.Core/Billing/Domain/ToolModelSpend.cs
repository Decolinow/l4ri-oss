using System.Collections.Concurrent;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>One model call a tool made on behalf of the run (a vision call, for example), as the run's cost accounting sees it.</summary>
/// <param name="Purpose">What the call was for (<c>vision</c>).</param>
/// <param name="Provider">The provider that answered.</param>
/// <param name="ModelId">The model that answered.</param>
/// <param name="Usage">The tokens the call used, when the provider reported them.</param>
/// <param name="CostUsd">The estimated cost in US dollars; <c>null</c> when no USD price is known (the call is then not counted against the cost ceiling).</param>
/// <param name="DurationMs">How long the call took, in milliseconds.</param>
public sealed record ToolModelCall(
    string Purpose,
    string? Provider,
    string? ModelId,
    TokenUsage? Usage,
    decimal? CostUsd,
    long? DurationMs = null);

/// <summary>One media generation (image, speech, video and so on) a tool made on behalf of the run.</summary>
/// <param name="Kind">The kind of media.</param>
/// <param name="Provider">The provider that generated it.</param>
/// <param name="ModelId">The model, when it is known.</param>
/// <param name="Cost">The estimated cost; <c>null</c> when no price is known.</param>
/// <param name="Currency">The currency of <paramref name="Cost"/>; <c>null</c> with no cost.</param>
/// <param name="Key">Identifies the generation, so a result read twice in one tool call is listed once; <c>null</c> lists every report.</param>
public sealed record ToolGeneration(
    string Kind,
    string Provider,
    string? ModelId,
    decimal? Cost,
    string? Currency,
    string? Key = null);

/// <summary>
/// The model calls made while one tool call runs. The tool pipeline opens a collector around every tool call; a service a tool uses
/// (the image analysis service, for example) reports each provider call to <see cref="Current"/>, and the pipeline adds their cost to the
/// result of the tool call, so the cost of the run, and its cost ceiling, count them exactly once. Outside a tool call there is no
/// collector and reporting does nothing. A tool call that starts its own run opens its own collector, so the calls of the child run are
/// never reported to the tool call of its parent as well.
/// </summary>
public sealed class ToolModelSpend
{
    private static readonly AsyncLocal<ToolModelSpend?> CurrentValue = new();
    private readonly ConcurrentQueue<ToolModelCall> _calls = new();
    private readonly ConcurrentQueue<ToolGeneration> _generations = new();

    /// <summary>The collector of the tool call in progress, or <c>null</c> outside one.</summary>
    public static ToolModelSpend? Current => CurrentValue.Value;

    /// <summary>The calls reported so far, in order.</summary>
    public IReadOnlyList<ToolModelCall> Calls => [.. _calls];

    /// <summary>The media generations reported so far, in order. Their cost is not part of <see cref="TotalCostUsd"/>.</summary>
    public IReadOnlyList<ToolGeneration> Generations => [.. _generations.DistinctBy(generation => generation.Key ?? Guid.NewGuid().ToString())];

    /// <summary>The cost of the reported calls in USD; calls without a known price add nothing.</summary>
    public decimal TotalCostUsd => _calls.Sum(call => call.CostUsd ?? 0m);

    /// <summary>Opens a collector; disposing the returned scope restores the previous one.</summary>
    public static Scope Begin()
    {
        var previous = CurrentValue.Value;
        var spend = new ToolModelSpend();
        CurrentValue.Value = spend;
        return new Scope(spend, previous);
    }

    /// <summary>Reports one model call to the collector of the tool call in progress; does nothing outside one.</summary>
    public static void Report(ToolModelCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        CurrentValue.Value?._calls.Enqueue(call);
    }

    /// <summary>Reports one media generation to the collector of the tool call in progress; does nothing outside one.</summary>
    public static void ReportGeneration(ToolGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        CurrentValue.Value?._generations.Enqueue(generation);
    }

    /// <summary>An open collector.</summary>
    public sealed class Scope : IDisposable
    {
        private readonly ToolModelSpend? _previous;
        private bool _disposed;

        internal Scope(ToolModelSpend spend, ToolModelSpend? previous)
        {
            Spend = spend;
            _previous = previous;
        }

        /// <summary>The collector this scope opened.</summary>
        public ToolModelSpend Spend { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentValue.Value = _previous;
        }
    }
}
