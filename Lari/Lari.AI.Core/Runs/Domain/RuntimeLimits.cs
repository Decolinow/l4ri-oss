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
        int MaxActiveSkillsPerConversation = DefaultMaxActiveSkillsPerConversation)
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
    }

    /// <summary>Most catalog skills that can be active in one chat session at the same time; 0 keeps a skill active for its own run only.</summary>
    public int MaxActiveSkillsPerConversation
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum model iterations per run.</summary>
    public int MaxIterations
    {
        get;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; }
    }

    /// <summary>Maximum tool calls per run.</summary>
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

    /// <summary>The limits of a run with no explicit configuration, the same as <c>new RuntimeLimits()</c>: 5 minute run, 60 second tool call, 5 minute stream idle timeout, constructor defaults for every count.</summary>
    public static RuntimeLimits Default => new();

    private static TimeSpan NonNegative(TimeSpan value)
        => value < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(value), value, "Duration must not be negative; use TimeSpan.Zero for no limit.")
            : value;
}
