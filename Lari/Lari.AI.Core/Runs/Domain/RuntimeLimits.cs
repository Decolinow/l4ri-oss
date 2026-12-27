namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// Per-run execution caps. Counts must be zero or greater; a zero count is a real cap of zero, not "unlimited".
/// Durations are different: <see cref="TimeSpan.Zero"/> means no limit, but only when it is passed explicitly. An omitted
/// duration takes the safe default (5 minute run, 60 second tool call, 5 minute stream idle), so <c>new RuntimeLimits()</c> and
/// <see cref="Default"/> are the same limits and a single argument such as <c>new RuntimeLimits(MaxIterations: 3)</c> keeps the
/// durations bounded. A negative value is rejected with <see cref="ArgumentOutOfRangeException"/>, at construction and in a
/// <c>with</c> expression alike.
/// </summary>
public sealed record RuntimeLimits
{
    /// <summary>Default of <see cref="MaxRunCostUsd"/>: 5 US dollars.</summary>
    public const decimal DefaultMaxRunCostUsd = 5.00m;

    /// <summary>Default of <see cref="MaxExecutionDuration"/>: 5 minutes.</summary>
    public static readonly TimeSpan DefaultMaxExecutionDuration = TimeSpan.FromMinutes(5);

    /// <summary>Default of <see cref="MaxIndividualToolDuration"/>: 60 seconds.</summary>
    public static readonly TimeSpan DefaultMaxIndividualToolDuration = TimeSpan.FromSeconds(60);

    /// <summary>Default of <see cref="ModelStreamIdleTimeout"/>: 5 minutes.</summary>
    public static readonly TimeSpan DefaultModelStreamIdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Default of <see cref="MaxActiveSkillsPerConversation"/>.</summary>
    public const int DefaultMaxActiveSkillsPerConversation = 8;

    /// <summary>Default of <see cref="MaxPausedTranscriptBytes"/>: 1 MiB.</summary>
    public const int DefaultMaxPausedTranscriptBytes = 1_048_576;

    /// <summary>
    /// Creates the limits. An omitted count has the default shown in the signature; an omitted (<c>null</c>) duration has the safe
    /// default (<see cref="DefaultMaxExecutionDuration"/>, <see cref="DefaultMaxIndividualToolDuration"/>,
    /// <see cref="DefaultModelStreamIdleTimeout"/>); pass <see cref="TimeSpan.Zero"/> for no limit.
    /// </summary>
    /// <param name="MaxIterations">Maximum model iterations per run.</param>
    /// <param name="MaxToolCalls">Maximum tool calls per run.</param>
    /// <param name="MaxDelegationDepth">Maximum depth of agent-to-agent delegation.</param>
    /// <param name="MaxParallelToolCalls">Maximum tool calls executed concurrently within one round.</param>
    /// <param name="MaxExecutionDuration">Wall-clock limit for the whole run. Omitted: 5 minutes. <see cref="TimeSpan.Zero"/> means no limit.</param>
    /// <param name="MaxIndividualToolDuration">Wall-clock limit for one tool call. Omitted: 60 seconds. <see cref="TimeSpan.Zero"/> means no limit.</param>
    /// <param name="MaxChildAgents">Maximum child agents a run may spawn.</param>
    /// <param name="MaxAutoDelegationTargets">Maximum candidate targets considered for automatic delegation.</param>
    /// <param name="MaxContextCompactionRetries">Maximum context compaction attempts after a context-length error.</param>
    /// <param name="MaxPausedTranscriptBytes">Largest serialized model transcript (UTF-8 bytes) a run without durable history may store when it pauses for an approval. Must be positive.</param>
    /// <param name="ModelStreamIdleTimeout">Longest a model stream may stay silent (no chunk) before the call fails. Omitted: 5 minutes. <see cref="TimeSpan.Zero"/> means no limit.</param>
    /// <param name="MaxActiveSkillsPerConversation">Most catalog skills that can be active in one chat session at the same time (see read_skill). 0 keeps a skill active for the run that read it only.</param>
    /// <param name="MaxRootIterations">Most model iterations the whole delegation tree of one root run may use, the root and every delegated child together. Omitted: no tree-wide cap (each run keeps its own <paramref name="MaxIterations"/>, which an agent can override).</param>
    /// <param name="MaxRootToolCalls">Most tool calls the whole delegation tree of one root run may make. Omitted: no tree-wide cap (each run keeps its own <paramref name="MaxToolCalls"/>).</param>
    /// <param name="MaxPaidToolCallsPerRun">Most calls of tools marked <see cref="Lari.AI.Core.Tools.Domain.ToolDescriptor.IsPaid"/> the whole delegation tree may make. Over the cap a paid call is refused with an error the model can read. Omitted: no cap.</param>
    /// <param name="MaxRunCostUsd">Ceiling, in USD, of the cost one root run may reach (model usage plus the cost tools report), counted across its delegation tree. At the ceiling the run stops cleanly with a closing summary. Omitted: <see cref="DefaultMaxRunCostUsd"/>; for no ceiling set <see cref="MaxRunCostUsd"/> to <c>null</c> in a <c>with</c> expression.</param>
    /// <param name="MaxParallelDelegations">Most delegated children one round runs together: the leading delegation calls of a round start together up to this many. 1 runs every delegation of a round after the one before.</param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative, <paramref name="MaxPausedTranscriptBytes"/> is not positive, or a duration is negative.</exception>
    public RuntimeLimits(
        int MaxIterations = 8,
        int MaxToolCalls = 16,
        int MaxDelegationDepth = 3,
        int MaxParallelToolCalls = 4,
        TimeSpan? MaxExecutionDuration = null,
        TimeSpan? MaxIndividualToolDuration = null,
        int MaxChildAgents = 8,
        int MaxAutoDelegationTargets = 20,
        int MaxContextCompactionRetries = 2,
        int MaxPausedTranscriptBytes = DefaultMaxPausedTranscriptBytes,
        TimeSpan? ModelStreamIdleTimeout = null,
        int MaxActiveSkillsPerConversation = DefaultMaxActiveSkillsPerConversation,
        int? MaxRootIterations = null,
        int? MaxRootToolCalls = null,
        int? MaxPaidToolCallsPerRun = null,
        decimal? MaxRunCostUsd = null,
        int MaxParallelDelegations = 3)
    {
        // The property setters validate, so a constructor argument and a with-expression follow the same rules.
        this.MaxActiveSkillsPerConversation = MaxActiveSkillsPerConversation;
        this.MaxPausedTranscriptBytes = MaxPausedTranscriptBytes;
        this.MaxIterations = MaxIterations;
        this.MaxToolCalls = MaxToolCalls;
        this.MaxDelegationDepth = MaxDelegationDepth;
        this.MaxParallelToolCalls = MaxParallelToolCalls;
        this.MaxExecutionDuration = MaxExecutionDuration ?? DefaultMaxExecutionDuration;
        this.MaxIndividualToolDuration = MaxIndividualToolDuration ?? DefaultMaxIndividualToolDuration;
        this.MaxChildAgents = MaxChildAgents;
        this.MaxAutoDelegationTargets = MaxAutoDelegationTargets;
        this.MaxContextCompactionRetries = MaxContextCompactionRetries;
        this.ModelStreamIdleTimeout = ModelStreamIdleTimeout ?? DefaultModelStreamIdleTimeout;
        this.MaxRootIterations = MaxRootIterations;
        this.MaxRootToolCalls = MaxRootToolCalls;
        this.MaxPaidToolCallsPerRun = MaxPaidToolCallsPerRun;
        this.MaxRunCostUsd = MaxRunCostUsd ?? DefaultMaxRunCostUsd;
        this.MaxParallelDelegations = MaxParallelDelegations;
    }

    /// <summary>Most delegated children one round runs together; 1 runs the delegations of a round one after the other. At least 1.</summary>
    public int MaxParallelDelegations
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value); field = value; }
    }

    /// <summary>Most model iterations the whole delegation tree of one root run may use; <c>null</c> for no tree-wide cap. See <see cref="MaxIterations"/> for the per-run count.</summary>
    public int? MaxRootIterations
    {
        get;
        init { if (value is { } count) ArgumentOutOfRangeException.ThrowIfNegative(count); field = value; }
    }

    /// <summary>Most tool calls the whole delegation tree of one root run may make; <c>null</c> for no tree-wide cap. See <see cref="MaxToolCalls"/> for the per-run count.</summary>
    public int? MaxRootToolCalls
    {
        get;
        init { if (value is { } count) ArgumentOutOfRangeException.ThrowIfNegative(count); field = value; }
    }

    /// <summary>Most calls of paid tools (<see cref="Lari.AI.Core.Tools.Domain.ToolDescriptor.IsPaid"/>) one root run's delegation tree may make; <c>null</c> for no cap.</summary>
    public int? MaxPaidToolCallsPerRun
    {
        get;
        init { if (value is { } count) ArgumentOutOfRangeException.ThrowIfNegative(count); field = value; }
    }

    /// <summary>Ceiling in USD of the cost one root run may reach across its delegation tree; <c>null</c> for no ceiling.</summary>
    public decimal? MaxRunCostUsd
    {
        get;
        init { if (value is { } amount) ArgumentOutOfRangeException.ThrowIfNegative(amount); field = value; }
    }

    /// <summary>Most catalog skills that can be active in one chat session at the same time; 0 keeps a skill active for its own run only.</summary>
    public int MaxActiveSkillsPerConversation
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum model iterations per run. One run is one agent turn: a delegated child has its own count, and an agent can override it with <c>AgentDefinition.MaxIterations</c>. <see cref="MaxRootIterations"/> caps the whole tree.</summary>
    public int MaxIterations
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum tool calls per run. One run is one agent turn: a delegated child has its own count, and an agent can override it with <c>AgentDefinition.MaxToolCalls</c>. <see cref="MaxRootToolCalls"/> caps the whole tree.</summary>
    public int MaxToolCalls
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum depth of agent-to-agent delegation.</summary>
    public int MaxDelegationDepth
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum tool calls executed concurrently within one round.</summary>
    public int MaxParallelToolCalls
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Wall-clock limit for the whole run. <see cref="TimeSpan.Zero"/> means no limit.</summary>
    public TimeSpan MaxExecutionDuration
    {
        get;
        init { field = NonNegative(value); }
    }

    /// <summary>Wall-clock limit for one tool call. <see cref="TimeSpan.Zero"/> means no limit.</summary>
    public TimeSpan MaxIndividualToolDuration
    {
        get;
        init { field = NonNegative(value); }
    }

    /// <summary>
    /// Longest a limit of one tool (<see cref="Lari.AI.Core.Agents.Domain.AgentToolLimit.TimeoutSeconds"/>) may let a call take: the
    /// organization's limit. <c>null</c> for no ceiling.
    /// </summary>
    public TimeSpan? ToolDurationCeiling { get; init; }

    /// <summary>Maximum child agents a run may spawn.</summary>
    public int MaxChildAgents
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum candidate targets considered for automatic delegation.</summary>
    public int MaxAutoDelegationTargets
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum context compaction attempts after a context-length error.</summary>
    public int MaxContextCompactionRetries
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Largest serialized model transcript (UTF-8 bytes) a run without durable history may store when it pauses for an approval. Always positive.</summary>
    public int MaxPausedTranscriptBytes
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value); field = value; }
    }

    /// <summary>Longest a model stream may stay silent (no chunk, the time to first chunk included) before the call fails. <see cref="TimeSpan.Zero"/> means no limit.</summary>
    public TimeSpan ModelStreamIdleTimeout
    {
        get;
        init { field = NonNegative(value); }
    }

    /// <summary>
    /// How many times the runtime repeats a model call on the same model when the provider is unavailable or at its limit
    /// (see <c>ProviderFallbackPolicy</c>) before anything of the answer was streamed; after the last repeat the reserve models of the agent
    /// are tried. The default is 1; 0 repeats nothing. It is on top of the retries a provider client makes by itself. The wait before repeat
    /// <c>n</c> is <see cref="ModelCallRetryDelay"/> times 2 to the power <c>n - 1</c>, at most 30 seconds.
    /// </summary>
    public int ModelCallRetries
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    } = 1;

    /// <summary>The wait before the first repeat of a model call (<see cref="ModelCallRetries"/>); each further repeat waits twice as long. Default 1 second.</summary>
    public TimeSpan ModelCallRetryDelay
    {
        get;
        init { field = NonNegative(value); }
    } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// When true, the reserve models of an agent also answer a request the model refused, before anything of the answer was
    /// streamed. The default is false, because it changes which model answers.
    /// </summary>
    public bool FallbackOnRefusal { get; init; }

    /// <summary>
    /// When above zero, the answer text of a model stream is published in batches: the first chunk at once, then everything that arrived within
    /// this interval (or up to 2,048 characters) as one <c>OutputDeltaProduced</c> event, always before a reasoning event, a tool call or the end
    /// of the stream. Fewer events, hook passes, stored rows and sequence numbers per answer. Default 50 milliseconds; zero publishes every chunk as it arrives.
    /// </summary>
    public TimeSpan OutputDeltaCoalesceInterval
    {
        get;
        init { field = NonNegative(value); }
    } = TimeSpan.FromMilliseconds(50);

    /// <summary>The limits of a run with no explicit configuration, the same as <c>new RuntimeLimits()</c>: 5 minute run, 60 second tool call, 5 minute stream idle timeout, constructor defaults for every count.</summary>
    public static RuntimeLimits Default => new();

    private static TimeSpan NonNegative(TimeSpan value)
        => value < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(value), value, "Duration must not be negative; use TimeSpan.Zero for no limit.")
            : value;
}
